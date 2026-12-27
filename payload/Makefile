ifdef PS5_PAYLOAD_SDK
    include $(PS5_PAYLOAD_SDK)/toolchain/prospero.mk
else
    $(error PS5_PAYLOAD_SDK is undefined)
endif

ELF := pkg-receiver.elf
DIAG_ELF := pkg-receiver-diag.elf

CFLAGS := -Os -Wall -Werror

ifdef TEST_ONLY
    CFLAGS += -DTEST_ONLY
    ELF := pkg-receiver-testonly.elf
endif

.PHONY: all diag clean

all: $(ELF)

$(ELF): main.c
	$(CC) $(CFLAGS) -o $@ $^ -lkernel_sys -lSceNet
	$(STRIP) --strip-all $@

# Standalone diagnostic payload ("does it load, run and write a log?").
# No PC link, no install, no launcher. See diag.c.
diag: $(DIAG_ELF)

$(DIAG_ELF): diag.c
	$(CC) $(CFLAGS) -o $@ $^ -lkernel_sys -lSceNet
	$(STRIP) --strip-all $@

clean:
	rm -f $(ELF) $(DIAG_ELF)
