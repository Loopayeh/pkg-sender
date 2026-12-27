/* PKG Sender DIAG payload v5 - stage 4: home-launcher registration test
 *
 * A deliberately small, standalone diagnostic payload for PS5 firmware
 * 14.xx (and older) testing. It does NOT talk to the PC app:
 *   - no UDP beacon, no PC announce listening
 *   - does not install games
 *   - stage 1 (confirmed on 14.23): load + log + HTTP server + heartbeat
 *   - stage 2 (confirmed on 14.23): SYSTEM authid switch rc=0, verified
 *   - stage 3 (confirmed on 14.23): libSceIpmi + libSceAppInstUtil dlopen OK,
 *     Initialize + InstallByPackage symbols found, Initialize returned 0,
 *     payload stayed alive with init_rc=0 / ready=1
 *   - stage 4 (this build): mirrors what the full receiver's launcher thread
 *     does AFTER AppInstUtil init - stat/check /user/app/PKGS12800, mkdir,
 *     write sce_sys/param.json + icon0.png, dlsym
 *     sceAppInstUtilAppInstallTitleDir and CALL it, logging rc/errno.
 *     If the full receiver dies during its first seconds, this pinpoints
 *     whether the launcher registration is the culprit.
 *
 * What it does:
 *   1. single-instance guard: flock on /user/data/pkg-diag4.lock; HTTP port
 *      12800 preferred, fallback 12890/12891 when older DIAG instances are
 *      still running (no PS5 reboot needed). On a fallback port the log goes
 *      to /user/data/pkg-diag-s4.log so old instances can never corrupt it.
 *   2. shows a toast ("Loopayeh DIAG: payload loaded") -> proof it spawned
 *   3. opens the log file first, then writes every line there
 *   4. on FW 10+: kernel_set_ucred_authid(pid, AUTHID_SYSTEM) + verify
 *   5. serves the log over HTTP (page, /log, /api/version)
 *   6. heartbeat every 10 s with current authid + init/launcher state
 *   7. worker thread: AppInstUtil init test (step 5.x) then launcher test
 *      (step 7.x), every risky call logged+flushed BEFORE it runs
 *
 * Next: rebuild the full receiver with startup logging / skip fixes.
 */

#include <stdio.h>
#include <stdlib.h>
#include <stdarg.h>
#include <string.h>
#include <unistd.h>
#include <stdint.h>
#include <errno.h>
#include <time.h>
#include <pthread.h>
#include <sys/time.h>
#include <sys/socket.h>
#include <sys/syscall.h>
#include <sys/sysctl.h>
#include <sys/ioctl.h>
#include <sys/file.h>
#include <sys/stat.h>
#include <fcntl.h>
#include <dlfcn.h>
#include <net/if.h>
#include <netinet/in.h>
#include <arpa/inet.h>

#include <ps5/kernel.h>

#define DIAG_BUILD       "diag-stage4-20261227-01"
#define DIAG_STAGE       4
#define DIAG_THREAD_NAME "pkg-diag.elf"
#define DIAG_LOG_PATH    "/user/data/pkg-diag.log"
#define DIAG_LOG_PATH2   "/data/pkg-diag.log"
#define DIAG_LOG_PATH_ALT  "/user/data/pkg-diag-s4.log"
#define DIAG_LOG_PATH2_ALT "/data/pkg-diag-s4.log"
#define DIAG_LOCK_PATH   "/user/data/pkg-diag4.lock"
#define DIAG_PORT        12800
#define DIAG_PORT_ALT    12890
#define DIAG_PORT_ALT2   12891
#define LAUNCHER_TID     "PKGS12800"

#define AUTHID_SYSTEM    0x4801000000000013ULL

/* ── PS5 system notification (visible toast on the console) ──────────── */
typedef struct notify_request {
	char unused[45];
	char message[3075];
} notify_request_t;

int sceKernelSendNotificationRequest(int device, notify_request_t *request,
                                     size_t size, int unused);

static void
notify_user(const char *msg)
{
	notify_request_t req;

	memset(&req, 0, sizeof(req));
	snprintf(req.message, sizeof(req.message), "%s", msg);
	sceKernelSendNotificationRequest(0, &req, sizeof(req), 0);
}

/* ── Timestamped in-memory + file log ────────────────────────────────── */
static pthread_mutex_t g_log_lock = PTHREAD_MUTEX_INITIALIZER;
static char g_log[32768];
static size_t g_log_len = 0;
static FILE *g_logf = NULL;
static const char *g_log_path_used = "";
static long g_t0 = 0;

static long
now_ms(void)
{
	struct timeval tv;

	gettimeofday(&tv, NULL);
	return (long)(tv.tv_sec * 1000L + tv.tv_usec / 1000L);
}

static void
log_line(const char *fmt, ...)
{
	char msg[1024];
	char line[1200];
	va_list ap;
	long t;
	int n;

	va_start(ap, fmt);
	vsnprintf(msg, sizeof(msg), fmt, ap);
	va_end(ap);
	t = now_ms() - g_t0;
	n = snprintf(line, sizeof(line), "[%6ld ms] %s\n", t, msg);
	if (n <= 0)
		return;
	if ((size_t)n >= sizeof(line))
		n = (int)sizeof(line) - 1;

	pthread_mutex_lock(&g_log_lock);
	if (g_log_len + (size_t)n >= sizeof(g_log) - 1) {
		/* keep the newest part: drop the first third */
		size_t drop = g_log_len / 3;
		if (drop < 1)
			drop = 1;
		memmove(g_log, g_log + drop, g_log_len - drop);
		g_log_len -= drop;
	}
	memcpy(g_log + g_log_len, line, (size_t)n);
	g_log_len += (size_t)n;
	g_log[g_log_len] = '\0';
	if (g_logf) {
		fputs(line, g_logf);
		fflush(g_logf);
	}
	pthread_mutex_unlock(&g_log_lock);
}

static char *
log_snapshot(void)
{
	char *out = (char *)malloc(sizeof(g_log) + 1);

	if (!out)
		return NULL;
	pthread_mutex_lock(&g_log_lock);
	memcpy(out, g_log, g_log_len + 1);
	pthread_mutex_unlock(&g_log_lock);
	return out;
}

/* ── Console LAN IP (interface enumeration, routing-independent) ─────── */
static char g_lan_ip[64] = "";

static void
resolve_lan_ip(void)
{
	int fd = socket(AF_INET, SOCK_DGRAM, 0);
	struct ifconf ifc;
	char buf[1024];

	if (fd < 0)
		return;
	memset(&ifc, 0, sizeof(ifc));
	ifc.ifc_len = sizeof(buf);
	ifc.ifc_buf = buf;
	if (ioctl(fd, SIOCGIFCONF, &ifc) == 0) {
		char *cp = buf;
		char *end = buf + ifc.ifc_len;
		while (cp + sizeof(struct ifreq) - sizeof(struct sockaddr) < end) {
			struct ifreq *r = (struct ifreq *)cp;
			struct sockaddr_in *a;
			size_t sz;
			if (r->ifr_addr.sa_len == 0)
				break;
			sz = _SIZEOF_ADDR_IFREQ(*r);
			if ((size_t)(end - cp) < sz)
				break;
			if (r->ifr_addr.sa_family == AF_INET) {
				if (ioctl(fd, SIOCGIFFLAGS, r) == 0 &&
				    (r->ifr_flags & IFF_UP) &&
				    !(r->ifr_flags & IFF_LOOPBACK)) {
					a = (struct sockaddr_in *)&r->ifr_addr;
					if (a->sin_addr.s_addr != htonl(INADDR_LOOPBACK) &&
					    a->sin_addr.s_addr != htonl(INADDR_ANY)) {
						inet_ntop(AF_INET, &a->sin_addr, g_lan_ip,
						    sizeof(g_lan_ip));
						break;
					}
				}
			}
			cp += sz;
		}
	}
	if (g_lan_ip[0]) {
		close(fd);
		return;
	}
	{
		struct sockaddr_in dst, local;
		socklen_t llen;

		memset(&dst, 0, sizeof(dst));
		dst.sin_family = AF_INET;
		dst.sin_port = htons(53);
		dst.sin_addr.s_addr = htonl(0x08080808);
		if (connect(fd, (struct sockaddr *)&dst, sizeof(dst)) != 0) {
			close(fd);
			return;
		}
		llen = sizeof(local);
		memset(&local, 0, sizeof(local));
		if (getsockname(fd, (struct sockaddr *)&local, &llen) == 0 &&
		    local.sin_family == AF_INET &&
		    local.sin_addr.s_addr != htonl(INADDR_LOOPBACK) &&
		    local.sin_addr.s_addr != htonl(INADDR_ANY))
			inet_ntop(AF_INET, &local.sin_addr, g_lan_ip, sizeof(g_lan_ip));
		close(fd);
	}
}

/* ── Firmware + identity (read-only in stage 1) ──────────────────────── */
static int g_fw_major = 0;
static uint32_t g_fw_code = 0;
static uint64_t g_auth_before = 0;
static uint64_t g_auth_after = 0;
static int g_auth_switched = 0;   /* 1 = verified SYSTEM, -1 = failed, 0 = n/a */
static int g_auth_set_rc = -999;
static int g_auth_set_errno = 0;
static int g_lock_fd = -1;
static char g_fw_text[256] = "";
static int g_port = 0;
static volatile unsigned long g_hits = 0;

/* Stage 3: AppInstUtil test state (written by appinst_worker, read by HTTP) */
typedef int (*diag_init_fn)(void);
typedef int (*diag_install_fn)(const void *, void *, void *);
static void *g_ipmilib = NULL;
static void *g_applib = NULL;
static diag_init_fn g_p_init = NULL;
static diag_install_fn g_p_install = NULL;
static const char *volatile g_init_state = "not started";
static volatile int g_init_rc = -999;
static volatile int g_init_errno = 0;
static volatile int g_installer_ready = 0;
static volatile int g_ipmi_loaded = 0;
static volatile int g_applib_loaded = 0;
static volatile int g_init_symbol = 0;
static volatile int g_install_symbol = 0;

/* Stage 4: launcher registration test state */
typedef int (*diag_titledir_fn)(const char *, const char *, void *);
static const char *volatile g_launcher_state = "not started";
static volatile int g_launcher_rc = -999;
static volatile int g_launcher_errno = 0;
static volatile int g_titledir_symbol = 0;

/* Same embedded files the real receiver registers the home shortcut with. */
__asm__(
".section .rodata\n"
".global diag_launcher_param\n"
".global diag_launcher_param_end\n"
".global diag_launcher_param_size\n"
".align 16\n"
"diag_launcher_param:\n"
".incbin \"launcher_param.json\"\n"
"diag_launcher_param_end:\n"
"diag_launcher_param_size:\n"
".quad diag_launcher_param_end - diag_launcher_param\n"
".previous\n");
extern const unsigned char diag_launcher_param[];
extern const size_t diag_launcher_param_size;

__asm__(
".section .rodata\n"
".global diag_launcher_icon\n"
".global diag_launcher_icon_end\n"
".global diag_launcher_icon_size\n"
".align 16\n"
"diag_launcher_icon:\n"
".incbin \"icon0.png\"\n"
"diag_launcher_icon_end:\n"
"diag_launcher_icon_size:\n"
".quad diag_launcher_icon_end - diag_launcher_icon\n"
".previous\n");
extern const unsigned char diag_launcher_icon[];
extern const size_t diag_launcher_icon_size;

static int
detect_firmware_major(void)
{
	char buf[256];
	size_t sz = sizeof(buf);
	const char *p;
	char *end = NULL;
	uint32_t code;

	g_fw_code = (uint32_t)kernel_get_fw_version();
	memset(g_fw_text, 0, sizeof(g_fw_text));
	if (sysctlbyname("kern.version", buf, &sz, NULL, 0) == 0) {
		buf[sizeof(buf) - 1] = '\0';
		snprintf(g_fw_text, sizeof(g_fw_text), "%s", buf);
		p = strstr(buf, "releases/");
		if (p) {
			int v = 0;
			p += 9;
			while (*p >= '0' && *p <= '9') {
				v = v * 10 + (*p - '0');
				p++;
			}
			if (v > 0 && v < 100)
				return v;
		}
		p = strstr(buf, "FreeBSD ");
		if (p) {
			p = strchr(p + 8, ' ');
			if (p)
				p++;
		}
		if (!p)
			p = buf;
		while (*p && *p != '\n') {
			if (*p >= '0' && *p <= '9') {
				long maj = strtol(p, &end, 10);
				if (end && end[0] == '.' && end[1] >= '0' &&
				    end[1] <= '9' && end[2] >= '0' && end[2] <= '9' &&
				    maj > 0 && maj < 100)
					return (int)maj;
				if (end == p)
					break;
				p = end;
				continue;
			}
			p++;
		}
	}
	code = g_fw_code;
	if (code) {
		unsigned hi = (code >> 24) & 0xff;
		int major = (int)(((hi >> 4) & 0xf) * 10 + (hi & 0xf));
		if (major > 0 && major < 100)
			return major;
	}
	return 0;
}

/* ── Single-instance guard (v3: prevents two payloads corrupting one log) ── */
static int
acquire_single_instance(void)
{
	int fd;
	char buf[32];
	int n;

	fd = open(DIAG_LOCK_PATH, O_RDWR | O_CREAT, 0644);
	if (fd < 0)
		return -1;   /* cannot open lock file - fixed port 12800 still guards */
	if (flock(fd, LOCK_EX | LOCK_NB) != 0) {
		int e = errno;
		close(fd);
		if (e == EWOULDBLOCK || e == EAGAIN)
			return -2;   /* another stage-2 DIAG instance holds the lock */
		return -1;       /* flock unsupported here - ports still guard */
	}
	n = snprintf(buf, sizeof(buf), "%d\n", (int)getpid());
	if (n > 0) {
		ssize_t wr;
		if (ftruncate(fd, 0) == 0) {
			wr = write(fd, buf, (size_t)n);
			(void)wr;
		}
	}
	g_lock_fd = fd;
	return 0;
}

/* ── Stage 2: switch this process to the SYSTEM authid and verify it ──── */
static void
prepare_system_authid(void)
{
	pid_t pid = getpid();
	uint64_t cur, now;
	const char *state;
	int rc;

	cur = kernel_get_ucred_authid(pid);
	g_auth_before = cur;
	g_auth_after = cur;
	log_line("auth_before: 0x%016llX %s", (unsigned long long)cur,
	    cur == AUTHID_SYSTEM ? "(SYSTEM)" : "(not SYSTEM)");
	log_line("step 2 OK: firmware + process authid read");

	if (g_fw_major < 10) {
		log_line("step 3 SKIP: fw %d < 10 - SYSTEM authid switch not needed",
		    g_fw_major);
		return;
	}
	if (cur == AUTHID_SYSTEM) {
		g_auth_switched = 1;
		g_auth_set_rc = 0;
		log_line("step 3 OK: process is already SYSTEM (0x%016llX)",
		    (unsigned long long)cur);
		return;
	}
	if (cur == 0) {
		/* same guard as the real receiver: never try to switch from 0 */
		g_auth_switched = -1;
		g_auth_set_rc = -1;
		log_line("step 3 FAILED: authid read returned 0 - switch not attempted");
		notify_user("Loopayeh DIAG: authid read 0 - switch skipped");
		return;
	}

	errno = 0;
	rc = kernel_set_ucred_authid(pid, AUTHID_SYSTEM);
	g_auth_set_rc = rc;
	g_auth_set_errno = errno;
	now = kernel_get_ucred_authid(pid);
	g_auth_after = now;
	if (rc == 0 && now == AUTHID_SYSTEM) {
		g_auth_switched = 1;
		state = "OK - SYSTEM authid verified";
		notify_user("Loopayeh DIAG: authid -> SYSTEM OK");
	} else {
		g_auth_switched = -1;
		state = "FAILED - not SYSTEM";
		notify_user("Loopayeh DIAG: SYSTEM switch FAILED");
	}
	log_line("step 3 %s: kernel_set_ucred_authid(SYSTEM) rc=%d errno=%d "
	    "before=0x%016llX after=0x%016llX",
	    g_auth_switched == 1 ? "OK" : "FAILED", rc, g_auth_set_errno,
	    (unsigned long long)g_auth_before, (unsigned long long)now);
	log_line("auth_after : 0x%016llX (%s)", (unsigned long long)now, state);
}

/* ── Stage 4: launcher registration test (mirrors launcher_install_if_needed) ── */
static int
diag_write_file_once(const char *path, const unsigned char *data, size_t size)
{
	struct stat st;
	FILE *f;

	if (stat(path, &st) == 0)
		return 0;
	if (errno != ENOENT)
		return -1;
	f = fopen(path, "wb");
	if (!f)
		return -1;
	if (fwrite(data, size, 1, f) != 1) {
		fclose(f);
		return -1;
	}
	fclose(f);
	return 0;
}

static void
launcher_test(void)
{
	char dir[128], sdir[160], pj[192], ip[192];
	struct stat st;
	diag_titledir_fn p_titledir;
	int rc;

	g_launcher_state = "checking files";
	log_line("step 7: launcher test starting (authid=0x%016llX)",
	    (unsigned long long)kernel_get_ucred_authid(getpid()));
	snprintf(dir, sizeof(dir), "/user/app/%s", LAUNCHER_TID);
	snprintf(sdir, sizeof(sdir), "%s/sce_sys", dir);
	snprintf(pj, sizeof(pj), "%s/param.json", sdir);
	snprintf(ip, sizeof(ip), "%s/icon0.png", sdir);
	if (stat(dir, &st) == 0) {
		int has_pj = (stat(pj, &st) == 0);
		int has_ip = (stat(ip, &st) == 0);
		log_line("step 7.1: %s exists (param.json=%s icon0.png=%s)",
		    dir, has_pj ? "yes" : "no", has_ip ? "yes" : "no");
		if (has_pj && has_ip) {
			g_launcher_rc = 0;
			g_titledir_symbol = -1; /* call skipped */
			g_launcher_state = "already installed - skipped";
			log_line("step 7 SKIP: launcher files already present - registration not called");
			notify_user("Loopayeh DIAG: launcher already installed");
			return;
		}
	} else {
		log_line("step 7.1: %s does not exist yet", dir);
	}

	g_launcher_state = "creating folders";
	errno = 0;
	if ((mkdir(dir, 0755) != 0 && errno != EEXIST) ||
	    (mkdir(sdir, 0755) != 0 && errno != EEXIST)) {
		g_launcher_errno = errno;
		g_launcher_rc = -1;
		g_launcher_state = "mkdir failed";
		log_line("step 7.2 FAILED: mkdir %s (errno=%d)", sdir, errno);
		notify_user("Loopayeh DIAG: launcher mkdir failed");
		return;
	}
	log_line("step 7.2 OK: folder %s ready", sdir);

	g_launcher_state = "writing files";
	if (diag_write_file_once(pj, diag_launcher_param,
	        diag_launcher_param_size) != 0 ||
	    diag_write_file_once(ip, diag_launcher_icon,
	        diag_launcher_icon_size) != 0) {
		g_launcher_errno = errno;
		g_launcher_rc = -2;
		g_launcher_state = "file write failed";
		log_line("step 7.3 FAILED: writing param.json / icon0.png (errno=%d)", errno);
		notify_user("Loopayeh DIAG: launcher file write failed");
		return;
	}
	log_line("step 7.3 OK: wrote param.json (%zu bytes) + icon0.png (%zu bytes)",
	    diag_launcher_param_size, diag_launcher_icon_size);

	g_launcher_state = "dlsym sceAppInstUtilAppInstallTitleDir";
	log_line("step 7.4: dlsym sceAppInstUtilAppInstallTitleDir ...");
	p_titledir = (diag_titledir_fn)dlsym(g_applib,
	    "sceAppInstUtilAppInstallTitleDir");
	g_titledir_symbol = p_titledir ? 1 : 0;
	if (!p_titledir) {
		const char *err = dlerror();
		g_launcher_rc = -3;
		g_launcher_state = "titledir symbol missing";
		log_line("step 7.4 FAILED: symbol not found (%s)", err ? err : "NULL");
		notify_user("Loopayeh DIAG: launcher symbol missing");
		return;
	}
	log_line("step 7.4 OK: sceAppInstUtilAppInstallTitleDir found");

	g_launcher_state = "calling sceAppInstUtilAppInstallTitleDir";
	log_line("step 7.5: calling sceAppInstUtilAppInstallTitleDir(\"%s\", \"/user/app/\", NULL) ...",
	    LAUNCHER_TID);
	errno = 0;
	rc = p_titledir(LAUNCHER_TID, "/user/app/", NULL);
	g_launcher_errno = errno;
	g_launcher_rc = rc;
	if (rc == 0) {
		g_launcher_state = "registration OK";
		log_line("step 7.5 OK: sceAppInstUtilAppInstallTitleDir returned 0");
		notify_user("Loopayeh DIAG: launcher install OK");
	} else {
		g_launcher_state = "registration failed - see launcher_rc";
		log_line("step 7.5 FAILED: sceAppInstUtilAppInstallTitleDir returned %d (0x%08X) errno=%d",
		    rc, (unsigned)rc, g_launcher_errno);
		notify_user("Loopayeh DIAG: launcher registration failed");
	}
	log_line("step 8 OK: stage 4 test finished, payload still alive");
}

/* ── Stage 3: AppInstUtil dlopen + initialize test (worker thread) ─────
 * Mirrors the full receiver's installer_init() + launcher thread on FW 10+:
 *   dlopen("libSceIpmi.sprx" or "/system/common/lib/libSceIpmi.sprx")
 *   dlopen("libSceAppInstUtil.sprx" or "/system/common/lib/libSceAppInstUtil.sprx")
 *   dlsym("sceAppInstUtilInitialize"), dlsym("sceAppInstUtilInstallByPackage")
 *   p_init()
 * Every step is logged and flushed BEFORE the risky call, so if AppInstUtil
 * kills the payload the last log line pinpoints the step. */
static void *
appinst_worker(void *arg)
{
	const char *err;
	void *h;
	int rc;

	(void)arg;
	sleep(2);   /* let the HTTP server loop + READY page start first */

	log_line("step 5: AppInstUtil test starting (authid=0x%016llX)",
	    (unsigned long long)kernel_get_ucred_authid(getpid()));

	/* 5.1 — Ipmi must be loaded before AppInstUtil (proven on 6.02) */
	g_init_state = "dlopen libSceIpmi";
	log_line("step 5.1: dlopen libSceIpmi.sprx ...");
	h = dlopen("libSceIpmi.sprx", RTLD_LAZY);
	if (h) {
		log_line("step 5.1a: dlopen(\"libSceIpmi.sprx\") OK");
	} else {
		err = dlerror();
		log_line("step 5.1a: dlopen(\"libSceIpmi.sprx\") failed: %s",
		    err ? err : "(no dlerror)");
		h = dlopen("/system/common/lib/libSceIpmi.sprx", RTLD_LAZY);
		if (h) {
			log_line("step 5.1b: dlopen(\"/system/common/lib/libSceIpmi.sprx\") OK");
		} else {
			err = dlerror();
			log_line("step 5.1b: dlopen(\"/system/common/lib/libSceIpmi.sprx\") failed: %s",
			    err ? err : "(no dlerror)");
		}
	}
	g_ipmilib = h;
	g_ipmi_loaded = h ? 1 : 0;
	log_line("step 5.1 %s: Ipmi %s", h ? "OK" : "FAILED",
	    h ? "loaded" : "not loaded");

	/* 5.2 — AppInstUtil library */
	g_init_state = "dlopen libSceAppInstUtil";
	log_line("step 5.2: dlopen libSceAppInstUtil.sprx ...");
	h = dlopen("libSceAppInstUtil.sprx", RTLD_LAZY);
	if (h) {
		log_line("step 5.2a: dlopen(\"libSceAppInstUtil.sprx\") OK");
	} else {
		err = dlerror();
		log_line("step 5.2a: dlopen(\"libSceAppInstUtil.sprx\") failed: %s",
		    err ? err : "(no dlerror)");
		h = dlopen("/system/common/lib/libSceAppInstUtil.sprx", RTLD_LAZY);
		if (h) {
			log_line("step 5.2b: dlopen(\"/system/common/lib/libSceAppInstUtil.sprx\") OK");
		} else {
			err = dlerror();
			log_line("step 5.2b: dlopen(\"/system/common/lib/libSceAppInstUtil.sprx\") failed: %s",
			    err ? err : "(no dlerror)");
		}
	}
	g_applib = h;
	g_applib_loaded = h ? 1 : 0;
	if (!h) {
		g_init_rc = -1;
		g_installer_ready = 0;
		g_init_state = "libSceAppInstUtil not found";
		log_line("step 5.2 FAILED: AppInstUtil sprx not found");
		notify_user("Loopayeh DIAG: AppInstUtil sprx missing");
		return NULL;
	}
	log_line("step 5.2 OK: AppInstUtil loaded");

	/* 5.3 — sceAppInstUtilInitialize symbol */
	g_init_state = "dlsym sceAppInstUtilInitialize";
	log_line("step 5.3: dlsym sceAppInstUtilInitialize ...");
	g_p_init = (diag_init_fn)dlsym(g_applib, "sceAppInstUtilInitialize");
	g_init_symbol = g_p_init ? 1 : 0;
	if (!g_p_init) {
		err = dlerror();
		log_line("step 5.3 FAILED: sceAppInstUtilInitialize not found (%s)",
		    err ? err : "NULL");
		g_init_rc = -2;
		g_installer_ready = 0;
		g_init_state = "sceAppInstUtilInitialize symbol missing";
		notify_user("Loopayeh DIAG: init symbol missing");
		return NULL;
	}
	log_line("step 5.3 OK: sceAppInstUtilInitialize found");

	/* 5.4 — sceAppInstUtilInstallByPackage symbol (dlsym only, not called) */
	g_init_state = "dlsym sceAppInstUtilInstallByPackage";
	log_line("step 5.4: dlsym sceAppInstUtilInstallByPackage ...");
	g_p_install = (diag_install_fn)dlsym(g_applib,
	    "sceAppInstUtilInstallByPackage");
	g_install_symbol = g_p_install ? 1 : 0;
	if (!g_p_install) {
		err = dlerror();
		log_line("step 5.4 FAILED: sceAppInstUtilInstallByPackage not found (%s)",
		    err ? err : "NULL");
		g_init_rc = -2;
		g_installer_ready = 0;
		g_init_state = "sceAppInstUtilInstallByPackage symbol missing";
		notify_user("Loopayeh DIAG: install symbol missing");
		return NULL;
	}
	log_line("step 5.4 OK: sceAppInstUtilInstallByPackage found");

	/* 5.5 — the risky call: sceAppInstUtilInitialize() */
	g_init_state = "calling sceAppInstUtilInitialize";
	log_line("step 5.5: calling sceAppInstUtilInitialize() (authid=0x%016llX) ...",
	    (unsigned long long)kernel_get_ucred_authid(getpid()));
	errno = 0;
	rc = g_p_init();
	g_init_errno = errno;
	g_init_rc = rc;
	g_installer_ready = (rc == 0) ? 1 : 0;
	log_line("step 5.5 %s: sceAppInstUtilInitialize returned %d (0x%08X) errno=%d",
	    rc == 0 ? "OK" : "FAILED", rc, (unsigned)rc, g_init_errno);
	if (rc == 0) {
		g_init_state = "init OK - installer ready";
		notify_user("Loopayeh DIAG: AppInstUtil init OK");
	} else {
		g_init_state = "init FAILED - see init_rc";
		notify_user("Loopayeh DIAG: AppInstUtil init FAILED");
	}
	log_line("step 6 OK: stage 3 test finished, payload still alive");
	launcher_test();
	return NULL;
}

/* ── Tiny HTTP log server ────────────────────────────────────────────── */
static int
make_server(int port)
{
	int fd, opt = 1;
	struct sockaddr_in sa;

	fd = socket(AF_INET, SOCK_STREAM, 0);
	if (fd < 0)
		return -1;
	setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &opt, sizeof(opt));
	memset(&sa, 0, sizeof(sa));
	sa.sin_family = AF_INET;
	sa.sin_addr.s_addr = htonl(INADDR_ANY);
	sa.sin_port = htons((uint16_t)port);
	if (bind(fd, (struct sockaddr *)&sa, sizeof(sa)) < 0 || listen(fd, 8) < 0) {
		close(fd);
		return -1;
	}
	return fd;
}

static void
send_all(int fd, const char *buf, size_t len)
{
	size_t off = 0;

	while (off < len) {
		ssize_t n = send(fd, buf + off, len - off, 0);
		if (n <= 0)
			break;
		off += (size_t)n;
	}
}

static void
send_reply(int fd, const char *status, const char *ctype,
           const char *body, size_t blen)
{
	char hdr[512];
	int n;

	n = snprintf(hdr, sizeof(hdr),
	    "HTTP/1.1 %s\r\nContent-Type: %s\r\nContent-Length: %zu\r\n"
	    "Cache-Control: no-store\r\nConnection: close\r\n\r\n",
	    status, ctype, blen);
	if (n > 0)
		send_all(fd, hdr, (size_t)n);
	if (blen > 0)
		send_all(fd, body, blen);
}

static void
json_escape(const char *in, char *out, size_t outsz)
{
	size_t o = 0;

	if (!outsz)
		return;
	for (; in && *in && o + 2 < outsz; in++) {
		unsigned char c = (unsigned char)*in;
		if (c == '"' || c == '\\') {
			out[o++] = '\\';
			out[o++] = (char)c;
		} else if (c == '\n') {
			out[o++] = '\\';
			out[o++] = 'n';
		} else if (c == '\r' || c == '\t') {
			out[o++] = ' ';
		} else if (c >= 0x20) {
			out[o++] = (char)c;
		}
	}
	out[o] = '\0';
}

static void
html_escape_into(const char *in, char *out, size_t outsz, size_t *pos)
{
	size_t o = *pos;

	for (; in && *in && o + 8 < outsz; in++) {
		switch (*in) {
		case '&': memcpy(out + o, "&amp;", 5); o += 5; break;
		case '<': memcpy(out + o, "&lt;", 4); o += 4; break;
		case '>': memcpy(out + o, "&gt;", 4); o += 4; break;
		default: out[o++] = *in; break;
		}
	}
	out[o] = '\0';
	*pos = o;
}

static void
handle_client(int fd)
{
	char req[2048];
	char method[16] = "", path[512] = "";
	char *log, *esc = NULL, *page = NULL;
	ssize_t n;
	long up = now_ms() - g_t0;

	n = recv(fd, req, sizeof(req) - 1, 0);
	if (n <= 0) {
		close(fd);
		return;
	}
	req[n] = '\0';
	if (sscanf(req, "%15s %511s", method, path) != 2) {
		send_reply(fd, "400 Bad Request", "text/plain; charset=utf-8", "bad request\n", 12);
		close(fd);
		return;
	}
	{
		char *q = strchr(path, '?');
		if (q)
			*q = '\0';
	}
	g_hits++;

	if (!strcmp(path, "/log") || !strcmp(path, "/api/log")) {
		log = log_snapshot();
		if (log) {
			send_reply(fd, "200 OK", "text/plain; charset=utf-8", log, strlen(log));
			free(log);
		} else {
			send_reply(fd, "500 Internal Server Error", "text/plain; charset=utf-8", "oom\n", 4);
		}
	} else if (!strcmp(path, "/api/version")) {
		char out[2048], kern[420], stbuf[160];
		char tbuf[64];
		time_t now = time(NULL);
		struct tm tmv;

		localtime_r(&now, &tmv);
		strftime(tbuf, sizeof(tbuf), "%Y-%m-%d %H:%M:%S", &tmv);
		char lstate[160];
		json_escape(g_fw_text, kern, sizeof(kern));
		json_escape(g_init_state, stbuf, sizeof(stbuf));
		json_escape(g_launcher_state, lstate, sizeof(lstate));
		snprintf(out, sizeof(out),
		    "{\"build\":\"" DIAG_BUILD "\",\"stage\":%d,"
		    "\"fw\":%d,\"fw_code\":\"0x%08X\",\"kern\":\"%s\","
		    "\"auth_before\":\"0x%016llX\",\"auth_after\":\"0x%016llX\","
		    "\"auth_switched\":%d,\"auth_set_rc\":%d,\"auth_set_errno\":%d,"
		    "\"init_state\":\"%s\",\"init_rc\":%d,\"init_errno\":%d,"
		    "\"installer_ready\":%d,\"ipmi_loaded\":%d,\"applib_loaded\":%d,"
		    "\"init_symbol\":%d,\"install_symbol\":%d,"
		    "\"launcher_state\":\"%s\",\"launcher_rc\":%d,"
		    "\"launcher_errno\":%d,\"titledir_symbol\":%d,"
		    "\"last_install_rc\":-999,\"lan_ip\":\"%s\",\"port\":%d,"
		    "\"uptime_ms\":%ld,\"http_hits\":%lu,\"log_file\":\"%s\","
		    "\"pid\":%d,\"time\":\"%s\"}",
		    DIAG_STAGE, g_fw_major, (unsigned)g_fw_code, kern,
		    (unsigned long long)g_auth_before,
		    (unsigned long long)g_auth_after, g_auth_switched,
		    g_auth_set_rc, g_auth_set_errno, stbuf,
		    g_init_rc, g_init_errno, g_installer_ready,
		    g_ipmi_loaded, g_applib_loaded, g_init_symbol,
		    g_install_symbol, lstate, g_launcher_rc, g_launcher_errno,
		    g_titledir_symbol, g_lan_ip, g_port, up,
		    g_hits, g_log_path_used, (int)getpid(), tbuf);
		send_reply(fd, "200 OK", "application/json; charset=utf-8", out, strlen(out));
	} else if (!strcmp(path, "/") || !strcmp(path, "/index.html")) {
		const char *head =
		    "<!doctype html><html><head><meta charset=\"utf-8\">"
		    "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
		    "<meta http-equiv=\"refresh\" content=\"4\">"
		    "<title>Loopayeh DIAG payload</title><style>"
		    "body{margin:0;background:#0d1016;color:#e8eef8;font:14px/1.5 Segoe UI,Arial,sans-serif}"
		    ".wrap{max-width:900px;margin:0 auto;padding:18px 16px 40px}"
		    ".ok{display:inline-block;background:#123524;color:#6ee7a8;border:1px solid #1f6b45;"
		    "padding:5px 12px;border-radius:99px;font-weight:700;font-size:13px}"
		    ".bad{display:inline-block;background:#3a1616;color:#ffb3ad;border:1px solid #7a3030;"
		    "padding:5px 12px;border-radius:99px;font-weight:700;font-size:13px}"
		    ".warn{display:inline-block;background:#3a2e12;color:#f6d58e;border:1px solid #7a5c23;"
		    "padding:5px 12px;border-radius:99px;font-weight:700;font-size:13px}"
		    "h1{font-size:20px;margin:12px 0 4px}.sub{color:#93a0b8;font-size:13px}"
		    ".kv{margin:14px 0;padding:10px 12px;background:#151a25;border:1px solid #232b3d;"
		    "border-radius:10px;font:12.5px/1.7 Consolas,monospace;white-space:pre-wrap;word-break:break-all}"
		    "pre{margin:12px 0 0;padding:12px;background:#0a0d13;border:1px solid #232b3d;border-radius:10px;"
		    "font:12px/1.55 Consolas,monospace;white-space:pre-wrap;word-break:break-word}";
		const char *tail = "</pre></div></body></html>";
		const char *sw_txt, *badge2, *badge3, *badge4, *titledir_txt;
		size_t cap, pos = 0;
		char kv[2300];

		log = log_snapshot();
		esc = (char *)malloc(sizeof(g_log) * 6 + 64);
		page = (char *)malloc(sizeof(g_log) * 6 + 8192);
		if (!log || !esc || !page) {
			free(log); free(esc); free(page);
			send_reply(fd, "500 Internal Server Error", "text/plain; charset=utf-8", "oom\n", 4);
			close(fd);
			return;
		}
		esc[0] = '\0';
		html_escape_into(log, esc, sizeof(g_log) * 6 + 32, &pos);
		if (g_auth_switched == 1) {
			sw_txt = "OK - SYSTEM authid active";
			badge2 = " <span class=\"ok\">&#9679; SYSTEM AUTHID OK</span>";
		} else if (g_auth_switched < 0) {
			sw_txt = "FAILED - not SYSTEM";
			badge2 = " <span class=\"bad\">&#9679; SYSTEM SWITCH FAILED</span>";
		} else {
			sw_txt = "skipped - fw < 10 (not required)";
			badge2 = " <span class=\"warn\">&#9679; SYSTEM SWITCH SKIPPED</span>";
		}
		if (g_installer_ready == 1) {
			badge3 = " <span class=\"ok\">&#9679; APPINSTUTIL READY</span>";
		} else if (g_init_rc != -999) {
			badge3 = " <span class=\"bad\">&#9679; APPINSTUTIL INIT FAILED</span>";
		} else if (!strcmp((const char *)g_init_state, "not started")) {
			badge3 = " <span class=\"warn\">&#9679; APPINSTUTIL TEST PENDING</span>";
		} else {
			badge3 = " <span class=\"warn\">&#9679; APPINSTUTIL TEST RUNNING</span>";
		}
		if (g_launcher_rc == 0) {
			badge4 = " <span class=\"ok\">&#9679; LAUNCHER OK</span>";
		} else if (g_launcher_rc != -999) {
			badge4 = " <span class=\"bad\">&#9679; LAUNCHER FAILED</span>";
		} else if (!strcmp((const char *)g_launcher_state, "not started")) {
			badge4 = " <span class=\"warn\">&#9679; LAUNCHER TEST PENDING</span>";
		} else {
			badge4 = " <span class=\"warn\">&#9679; LAUNCHER TEST RUNNING</span>";
		}
		if (g_titledir_symbol == 1)
			titledir_txt = "OK";
		else if (g_titledir_symbol < 0)
			titledir_txt = "skipped";
		else
			titledir_txt = "-";
		snprintf(kv, sizeof(kv),
		    "build      : " DIAG_BUILD "\n"
		    "stage      : %d (SYSTEM authid + AppInstUtil init + launcher registration test)\n"
		    "fw         : %d   (code 0x%08X)\n"
		    "auth before: 0x%016llX %s\n"
		    "auth after : 0x%016llX %s\n"
		    "switch     : %s   (rc=%d errno=%d)\n"
		    "appinst    : state=%s\n"
		    "libs       : ipmi=%s  appinst=%s  init_sym=%s  install_sym=%s\n"
		    "init_rc    : %d (0x%08X)  errno=%d  installer_ready=%d\n"
		    "launcher   : state=%s   (rc=%d errno=%d titledir_sym=%s)\n"
		    "lan ip     : %s    port: %d\n"
		    "uptime     : %ld s    http hits: %lu    pid: %d\n"
		    "log file   : %s\n"
		    "open       : http://%s:%d/log",
		    DIAG_STAGE, g_fw_major, (unsigned)g_fw_code,
		    (unsigned long long)g_auth_before,
		    g_auth_before == AUTHID_SYSTEM ? "(SYSTEM)" : "(not SYSTEM)",
		    (unsigned long long)g_auth_after,
		    g_auth_after == AUTHID_SYSTEM ? "(SYSTEM)" : "(not SYSTEM)",
		    sw_txt, g_auth_set_rc, g_auth_set_errno, g_init_state,
		    g_ipmi_loaded ? "OK" : "-", g_applib_loaded ? "OK" : "-",
		    g_init_symbol ? "OK" : "-", g_install_symbol ? "OK" : "-",
		    g_init_rc, (unsigned)g_init_rc, g_init_errno, g_installer_ready,
		    g_launcher_state, g_launcher_rc, g_launcher_errno, titledir_txt,
		    g_lan_ip[0] ? g_lan_ip : "?", g_port, up / 1000, g_hits,
		    (int)getpid(), g_log_path_used,
		    g_lan_ip[0] ? g_lan_ip : "PS5-IP", g_port);
		cap = sizeof(g_log) * 6 + 8192;
		pos = 0;
		pos += (size_t)snprintf(page + pos, cap - pos,
		    "%s</style></head><body><div class=\"wrap\">"
		    "<span class=\"ok\">&#9679; PAYLOAD IS RUNNING</span>%s%s%s"
		    "<h1>Loopayeh PKG Sender &mdash; DIAG payload</h1>"
		    "<div class=\"sub\">Stage %d: switches the payload to the SYSTEM authid, mirrors the "
		    "receiver's AppInstUtil init, then tests the home-launcher registration "
		    "(/user/app/PKGS12800 + sceAppInstUtilAppInstallTitleDir). It does not connect to "
		    "the PC app and installs no games. Send a screenshot of this page (or the text below) "
		    "to Loopayeh.</div>"
		    "<div class=\"kv\">", head, badge2, badge3, badge4, DIAG_STAGE);
		{
			char *kvesc = (char *)malloc(sizeof(kv) * 4);
			size_t kp = 0;
			if (kvesc) {
				kvesc[0] = '\0';
				html_escape_into(kv, kvesc, sizeof(kv) * 4, &kp);
				pos += (size_t)snprintf(page + pos, cap - pos, "%s", kvesc);
				free(kvesc);
			}
		}
		pos += (size_t)snprintf(page + pos, cap - pos, "</div><pre>%s%s", esc, tail);
		send_reply(fd, "200 OK", "text/html; charset=utf-8", page, pos);
		free(log); free(esc); free(page);
	} else {
		const char *nf = "Not found. Open / (page), /log (text) or /api/version (JSON).\n";
		send_reply(fd, "404 Not Found", "text/plain; charset=utf-8", nf, strlen(nf));
	}
	close(fd);
}

/* ── Heartbeat: proves the payload keeps running ─────────────────────── */
static void *
heartbeat_worker(void *arg)
{
	int n = 0;

	(void)arg;
	for (;;) {
		uint64_t aid;
		sleep(10);
		n++;
		aid = kernel_get_ucred_authid(getpid());
		log_line("heartbeat #%d: alive, uptime=%lds, http_hits=%lu, authid=0x%016llX, init_rc=%d, ready=%d, launcher_rc=%d",
		    n, (now_ms() - g_t0) / 1000L, g_hits, (unsigned long long)aid,
		    g_init_rc, g_installer_ready, g_launcher_rc);
		if (n == 3)
			notify_user(aid == AUTHID_SYSTEM
			    ? "Loopayeh DIAG: alive 30s - SYSTEM OK"
			    : "Loopayeh DIAG: alive 30s - not SYSTEM");
	}
	return NULL;
}

int
main(void)
{
	char tbuf[64];
	time_t now;
	struct tm tmv;
	int srv = -1, lock_rc, port = 0;
	const char *primary_log, *fallback_log;

	g_t0 = now_ms();
	/* first thing: show we are alive (visible even if anything below dies) */
	notify_user("Loopayeh DIAG: payload loaded");

	syscall(SYS_thr_set_name, -1, DIAG_THREAD_NAME);

	/* 1) single instance guard (flock on pkg-diag3.lock). Older stage builds
	 * do not hold this lock, so they never block stage 3: if 12800 (and
	 * 12890) are busy we use 12891 + /user/data/pkg-diag-s3.log. */
	lock_rc = acquire_single_instance();
	if (lock_rc == -2) {
		notify_user("Loopayeh DIAG: stage-4 already running - not starting again");
		return 0;
	}
	srv = make_server(DIAG_PORT);
	if (srv >= 0) {
		port = DIAG_PORT;
		primary_log = DIAG_LOG_PATH;
		fallback_log = DIAG_LOG_PATH2;
	} else {
		srv = make_server(DIAG_PORT_ALT);
		if (srv >= 0) {
			port = DIAG_PORT_ALT;
			primary_log = DIAG_LOG_PATH_ALT;
			fallback_log = DIAG_LOG_PATH2_ALT;
		} else {
			srv = make_server(DIAG_PORT_ALT2);
			if (srv >= 0) {
				port = DIAG_PORT_ALT2;
				primary_log = DIAG_LOG_PATH_ALT;
				fallback_log = DIAG_LOG_PATH2_ALT;
			}
		}
	}
	if (srv < 0) {
		notify_user("Loopayeh DIAG: ports 12800/12890/12891 busy - exiting");
		return 0;
	}
	g_port = port;

	/* 2) open the log FIRST so header lines are captured on disk too */
	g_logf = fopen(primary_log, "w");
	if (g_logf) {
		g_log_path_used = primary_log;
	} else {
		g_logf = fopen(fallback_log, "w");
		if (g_logf)
			g_log_path_used = fallback_log;
	}

	log_line("==========================================================");
	log_line("Loopayeh PKG Sender - DIAG payload (stage %d: SYSTEM authid + AppInstUtil + launcher test)", DIAG_STAGE);
	log_line("build: %s", DIAG_BUILD);
	now = time(NULL);
	localtime_r(&now, &tmv);
	strftime(tbuf, sizeof(tbuf), "%Y-%m-%d %H:%M:%S", &tmv);
	log_line("step 1 OK: main() entered, pid=%d, thread=%s, time=%s",
	    (int)getpid(), DIAG_THREAD_NAME, tbuf);
	log_line("log file: %s (%s)", g_log_path_used[0] ? g_log_path_used : "none",
	    g_logf ? "opened, writing" : "could not open - log lives in memory/HTTP only");
	if (lock_rc == 0)
		log_line("single-instance: lock acquired (%s)", DIAG_LOCK_PATH);
	else
		log_line("single-instance: lock file unavailable - port %d is the guard", g_port);
	if (g_port != DIAG_PORT)
		log_line("port %d busy (old DIAG/receiver still running?) - using fallback port %d with its own log",
		    DIAG_PORT, g_port);

	g_fw_major = detect_firmware_major();
	log_line("fw_code   : 0x%08X", (unsigned)g_fw_code);
	log_line("fw_major  : %d", g_fw_major);
	log_line("kern      : %s", g_fw_text[0] ? g_fw_text : "(sysctl kern.version failed)");

	prepare_system_authid();
	if (g_auth_switched == 1) {
		notify_user("Loopayeh DIAG: SYSTEM authid OK - running");
	} else if (g_auth_switched < 0) {
		notify_user("Loopayeh DIAG: SYSTEM authid FAILED - payload still up");
	} else {
		snprintf(tbuf, sizeof(tbuf), "Loopayeh DIAG: fw=%d loaded & running",
		    g_fw_major);
		notify_user(tbuf);
	}

	resolve_lan_ip();
	log_line("lan_ip    : %s", g_lan_ip[0] ? g_lan_ip : "(not resolved)");
	log_line("step 4 OK: HTTP log server listening on 0.0.0.0:%d", g_port);
	log_line("READY: open  http://%s:%d/  in a browser on the same Wi-Fi/LAN",
	    g_lan_ip[0] ? g_lan_ip : "<PS5-IP>", g_port);
	log_line("Not connected to the PC app: no UDP beacon, no PC link, nothing installed.");
	snprintf(tbuf, sizeof(tbuf), "Loopayeh DIAG: http://%s:%d/",
	    g_lan_ip[0] ? g_lan_ip : "PS5-IP", g_port);
	notify_user(tbuf);

	{
		pthread_t hb;
		if (pthread_create(&hb, NULL, heartbeat_worker, NULL) == 0)
			pthread_detach(hb);
		else
			log_line("warning: heartbeat thread failed to start");
	}
	{
		pthread_t s3;
		if (pthread_create(&s3, NULL, appinst_worker, NULL) == 0)
			pthread_detach(s3);
		else
			log_line("warning: AppInstUtil worker thread failed to start");
	}

	for (;;) {
		int cl = accept(srv, NULL, NULL);
		if (cl < 0) {
			usleep(50000);
			continue;
		}
		handle_client(cl);
	}
	return 0;
}
