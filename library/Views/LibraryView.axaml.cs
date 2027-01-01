using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LoopDPI.Core;
using PkgSender.ViewModels;

namespace PkgSender.Views;

public partial class LibraryView : UserControl
{
    private readonly LibraryViewModel _m = new();
    private readonly List<GameItem> _all = new();
    private List<string> _roots = new();
    // One persistent file server for the whole app lifetime: re-creating it
    // per send would kill the console's in-flight download of the previous
    // PKG. New files get globally-unique ids, so parallel queues never clash.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _registry = new();
    private RangeFileServer? _server;
    // Stable url-id per local file, ACROSS app restarts: hash of path+size.
    // The old per-launch session tag orphaned every console-queued download
    // (endless 404s) and killed all covers whenever the app restarted, and
    // plain counters collide with the console's icon cache across launches.
    // Same file -> same URL forever (console resumes, icons stay cached);
    // changed file (new size) -> new URL (no stale bytes/icons).
    // _pathIds stays stable within one session too (needed for Resume).
    private readonly Dictionary<string, string> _pathIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Stable url-id for a file (hash of path+size, hex, url-safe).</summary>
    private static string StableId(string path, long size)
    {
        byte[] h = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(path.ToLowerInvariant() + "|" + size));
        return "lib-" + Convert.ToHexString(h)[..16].ToLowerInvariant();
    }

    /// <summary>Id for a game, stable across restarts; rotates when the file changes.</summary>
    private string IdFor(GameItem g)
    {
        lock (_runLock)
        {
            string want = StableId(g.Path, g.SizeBytes);
            if (!_pathIds.TryGetValue(g.Path, out string? id) || id != want)
                _pathIds[g.Path] = id = want;
            return id;
        }
    }

    /// <summary>Cover for cards/install queue: own icon, else the base game's
    /// icon from the same family (patches/DLCs often bundle no icon at all).
    /// Null when nobody in the family has one.</summary>
    private byte[]? EffectiveIcon(GameItem g)
    {
        if (g.IconData is { Length: > 0 })
            return g.IconData;
        if (string.IsNullOrEmpty(g.FamilyKey))
            return null;
        GameItem[] snap;
        lock (_runLock)
        {
            snap = _all.ToArray();
        }
        GameItem? best = null;
        foreach (var m in snap)
        {
            if (m.IconData is not { Length: > 0 } || m.FamilyKey != g.FamilyKey || m.Path == g.Path)
                continue;
            if (m.Role == "Game")
                return m.IconData;
            best ??= m;
        }
        return best?.IconData;
    }

    private readonly List<QueueItem> _runQueue = new();
    private readonly object _runLock = new();
    private bool _running;
    private volatile bool _copyStop; // copy poll loop reports "stopped" when set
    // Zero-config networking: real NIC subnets, beacon-first discovery.
    private List<LoopDPI.Core.LanNetwork> _nets = new();
    private readonly Avalonia.Threading.DispatcherTimer _liveTimer = new();
    private bool _liveBusy;
    private bool _detecting;
    private bool _sendingReceiver;
    // Search debounce: typing restarts this; only the last term filters.
    private readonly Avalonia.Threading.DispatcherTimer _searchTimer = new();
    private const int SearchDebounceMs = 1500;
    private int _filterGen;
    // Library sections: All / Games / Updates / DLC / Images (+ per-game drilldown).
    private string _category = "All";
    private string _familyFilterKey = "";
    private string _familyFilterTitle = "";
    // Cross-app handoff (PKG Viewer -> Send queue): inbox drain timer.
    private readonly Avalonia.Threading.DispatcherTimer _handoffTimer = new();
    private bool _handoffStarted;
    private bool _handoffDraining;

    public LibraryView()
    {
        AvaloniaXamlLoader.Load(this);
        DataContext = _m;
        var s = AppSettings.Load();
        _m.PsIp = s.PsIp;
        _m.PcIp = s.PcIp;
        _m.RemoteDir = s.RemoteDir;
        _roots = LibraryScanner.LoadRoots();
        _m.Search = "";
        var platformBox = this.FindControl<ComboBox>("PlatformBox");
        platformBox.ItemsSource = new List<string> { "All", "PS5", "PS4" };
        platformBox.SelectedIndex = 0;
        platformBox.SelectionChanged += (_, _) =>
        {
            _m.PlatformFilter = platformBox.SelectedItem as string ?? "All";
            ApplyFilter();
        };
        var sortBox = this.FindControl<ComboBox>("SortBox");
        sortBox.ItemsSource = new List<string> { "Name", "Size ↓", "Size ↑" };
        sortBox.SelectedIndex = 0;
        sortBox.SelectionChanged += (_, _) =>
        {
            _m.SortMode = sortBox.SelectedItem as string ?? "Name";
            ApplyFilter();
        };
        foreach (var (name, cat) in new[]
        {
            ("BtnCatAll", "All"), ("BtnCatGames", "Games"), ("BtnCatUpdates", "Updates"),
            ("BtnCatDlc", "DLC"), ("BtnCatImages", "Images"),
        })
        {
            var btn = this.FindControl<Button>(name);
            if (btn != null)
                btn.Click += (_, _) => SetCategory(cat, "");
        }
        var drillBack = this.FindControl<Button>("BtnDrillBack");
        if (drillBack != null)
            drillBack.Click += (_, _) =>
            {
                _familyFilterKey = "";
                _familyFilterTitle = "";
                UpdateCategoryUi();
                ApplyFilter();
            };
        _m.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LibraryViewModel.Search))
            {
                // Debounced: typing must never filter per keystroke.
                _searchTimer.Stop();
                _searchTimer.Start();
            }
            else if (e.PropertyName == nameof(LibraryViewModel.SequentialMode))
                RefreshReorderFlags();
        };
        this.FindControl<Button>("BtnAddFolder").Click += async (_, _) => await AddFolderAsync("Add a folder to scan for games");
        // Drag & drop: files/folders dropped anywhere on the window are
        // added as scan roots (folders directly, files via parent dir).
        var dropRoot = this.FindControl<Grid>("DropRoot");
        if (dropRoot != null)
        {
            dropRoot.AddHandler(DragDrop.DragOverEvent, (_, e) =>
            {
                if (e.Data.Contains(DataFormats.Files))
                    e.DragEffects = DragDropEffects.Copy;
            });
            dropRoot.AddHandler(DragDrop.DropEvent, async (_, e) => await DropAsync(e));
        }
        this.FindControl<Button>("BtnClearSearch").Click += (_, _) => { _m.Search = ""; ImmediateFilter(); };
        this.FindControl<Button>("BtnClearFilter").Click += (_, _) => { _m.Search = ""; ImmediateFilter(); };
        this.FindControl<CheckBox>("CompactBox").Checked += (_, _) => SetCompact(true);
        this.FindControl<CheckBox>("CompactBox").Unchecked += (_, _) => SetCompact(false);
        this.FindControl<Button>("BtnExpand").Click += (_, _) =>
        {
            var cb = this.FindControl<CheckBox>("CompactBox");
            if (cb != null) cb.IsChecked = false;
            SetCompact(false); // direct, in case the uncheck event misfires
        };
        // Auto-detect LAN addresses: PC IP is picked, never typed.
        _nets = LoopDPI.Core.NetDiscovery.GetLanNetworks();
        RefreshPcIps(selectForPs: _m.PsIp);
        this.FindControl<Avalonia.Controls.ComboBox>("PcIpBox").SelectionChanged += (_, _) =>
        {
            var box = this.FindControl<Avalonia.Controls.ComboBox>("PcIpBox");
            string addr = AddrOf(box.SelectedItem as string);
            if (!string.IsNullOrEmpty(addr))
            {
                _m.PcIp = addr;
                var keep = AppSettings.Load();
                keep.PsIp = _m.PsIp;
                keep.PcIp = _m.PcIp;
                keep.Save();
            }
        };
        if (_nets.Count == 0)
            _m.Status = "No network adapter — check cable/Wi-Fi.";
        this.FindControl<Button>("BtnGuide").Click += async (_, _) =>
        {
            var owner = Top as Window;
            if (owner != null)
                await new GuideWindow().ShowDialog(owner);
        };
        this.FindControl<Button>("BtnSendElf").Click += async (_, _) => await SendReceiverAsync();
        this.FindControl<Button>("BtnScanConsole").Click += async (_, _) => await AutoDetectAsync(forceScan: true);
        _liveTimer.Interval = TimeSpan.FromSeconds(5);
        _liveTimer.Tick += async (_, _) => await LiveProbeAsync();
        _liveTimer.Start();
        // Console-web installs (catalog page) pull /pkg/{id} without Send PKG:
        // poll them every second so progress + speed show in Send queue too.
        _consoleTimer.Interval = TimeSpan.FromMilliseconds(1000);
        _consoleTimer.Tick += (_, _) => ConsoleRowsTick();
        _consoleTimer.Start();
        // Search debounce: big archives freeze on per-keystroke filtering.
        // Typing restarts the timer; the filter runs once, off the UI thread.
        _searchTimer.Interval = TimeSpan.FromMilliseconds(SearchDebounceMs);
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); _ = RefreshFilterAsync(); };
        // External handoff: drain the file inbox while running (started with
        // the window, see StartHandoffBridge) so messages dropped while we
        // were closed, or by apps that prefer files over IPC, get queued.
        _handoffTimer.Interval = TimeSpan.FromMilliseconds(1500);
        _handoffTimer.Tick += async (_, _) => await DrainHandoffInboxAsync();
        _ = LiveProbeAsync();
        if (!s.AboutShown || PkgSender.Program.ForceAbout)
        {
            // First launch (or installer --first-install): show About
            // (support links), then start detection.
            Dispatcher.UIThread.Post(async () =>
            {
                var owner = Top as Window;
                if (owner != null)
                    await new AboutWindow().ShowDialog(owner);
                var st = AppSettings.Load();
                st.AboutShown = true;
                st.Save();
                _ = AutoDetectAsync();
            });
        }
        else
        {
            _ = AutoDetectAsync();
        }
        this.FindControl<Button>("BtnAddDrive").Click += async (_, _) => await AddDriveAsync();
        this.FindControl<Button>("BtnScan").Click += async (_, _) => await ScanFoldersAsync();
        this.FindControl<Button>("BtnClearLibrary").Click += async (_, _) => await ClearLibraryAsync();
        this.FindControl<Button>("BtnSend").Click += (_, _) => EnqueuePkgs();
        this.FindControl<Button>("BtnCopy").Click += async (_, _) => await CopyImagesAsync();
        this.FindControl<Button>("BtnAbout").Click += async (_, _) =>
        {
            var owner = Top as Window;
            if (owner != null)
                await new AboutWindow().ShowDialog(owner);
        };
        this.FindControl<Button>("BtnUpdate").Click += async (_, _) => await CheckUpdatesAsync(manual: true);
        if (s.UpdateCheck)
            _ = CheckUpdatesAsync(manual: false);
        this.FindControl<Button>("BtnShare").Click += (_, _) => ToggleShare();
        this.FindControl<Button>("BtnPauseAll").Click += (_, _) => TogglePauseAll();
        this.FindControl<Button>("BtnClearDone").Click += (_, _) =>
        {
            // Finished rows go; stuck rows (sending/queued with no live
            // transfer behind them) go too. Active downloads are untouched.
            lock (_runLock)
            {
                for (int i = _m.Queue.Count - 1; i >= 0; i--)
                {
                    var qi = _m.Queue[i];
                    if (qi.State == "sent" || qi.State == "failed")
                    {
                        _m.Queue.RemoveAt(i);
                    }
                    else if (!_activeIds.ContainsKey(qi) && !_runQueue.Contains(qi) && !_consoleRowIds.ContainsKey(qi))
                    {
                        _m.Queue.RemoveAt(i); // orphaned row, no worker owns it
                    }
                }
            }
            UpdateQueueLabel();
        };
        this.FindControl<ListBox>("GamesList").SelectionChanged += (_, _) =>
        {
            var box = this.FindControl<ListBox>("GamesList");
            var selected = new HashSet<GameItem>(
                box.SelectedItems?.Cast<GameItem>() ?? Enumerable.Empty<GameItem>());
            foreach (var g in _all)
                g.IsSelected = selected.Contains(g);
            // Selection-aware actions: PKGs light up Send, images light up
            // Copy; the other one goes dim so the right action is obvious.
            bool hasPkg = selected.Any(g => g.Role != "Image");
            bool hasImg = selected.Any(g => g.Role == "Image");
            var btnSend = this.FindControl<Button>("BtnSend");
            var btnCopy = this.FindControl<Button>("BtnCopy");
            btnSend.IsEnabled = hasPkg;
            btnCopy.IsEnabled = hasImg;
            btnSend.FontWeight = hasPkg ? FontWeight.Bold : FontWeight.Normal;
            btnCopy.FontWeight = hasImg ? FontWeight.Bold : FontWeight.Normal;
            // Active action takes the default blue style (same as Send);
            // otherwise it falls back to ghost, like every other button.
            btnCopy.Classes.Set("ghost", !hasImg);
            UpdateGamesLabel();
        };
        // Dense grid: columns follow the panel width so cards always fill
        // the row — no dead strip between the last card and the scrollbar.
        var gamesList = this.FindControl<ListBox>("GamesList");
        gamesList.LayoutUpdated += (_, _) =>
        {
            if (gamesList.ItemsPanelRoot is UniformGrid grid)
            {
                int cols = Math.Max(1, (int)(gamesList.Bounds.Width / 150));
                if (grid.Columns != cols)
                    grid.Columns = cols;
            }
        };
        // Double-click a card: PKGs queue for install, images copy to homebrew.
        this.FindControl<ListBox>("GamesList").DoubleTapped += async (_, e) =>
        {
            if ((e.Source as Control)?.DataContext is GameItem g)
            {
                if (g.Role == "Image")
                    await CopyImagesAsync(new[] { g });
                else
                    EnqueueGames(new[] { g });
            }
        };
        // Card buttons: family chip + direct Updates/DLC section links.
        this.FindControl<ListBox>("GamesList").AddHandler(Button.ClickEvent, OnCardLinkClick);
        // DLC folders list: open a game's DLC folder.
        var dlcFoldersList = this.FindControl<ItemsControl>("DlcFoldersList");
        if (dlcFoldersList != null)
            dlcFoldersList.AddHandler(Button.ClickEvent, OnDlcFolderClick);
        // Per-row Resume buttons live inside the queue DataTemplate.
        this.FindControl<ListBox>("QueueList").AddHandler(Button.ClickEvent, OnQueueButtonClick);
        // Right-click menus: library cards (location, copy, send, family) + queue rows.
        SetupContextMenus();
        UpdateCategoryUi();
        // No auto-scan at startup: the user presses Scan when ready.
        _m.Status = _roots.Count == 0 ? "Add a folder or drives first." : "Press Scan to load the library.";
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is Window w)
        {
            w.Opened += OnHostWindowOpened;
            w.Closed += OnHostWindowClosed;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window w)
        {
            w.Opened -= OnHostWindowOpened;
            w.Closed -= OnHostWindowClosed;
        }
        StopHandoffBridge();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnHostWindowOpened(object? sender, EventArgs e) => StartHandoffBridge();

    private void OnHostWindowClosed(object? sender, EventArgs e) => StopHandoffBridge();

    /// <summary>
    /// Main window is up: start the live handoff listener (advertised in
    /// %LOCALAPPDATA%\Loopayeh\Handoff\pkg-sender\ipc.json), drain the file
    /// inbox and apply any --enqueue paths that found no running instance.
    /// </summary>
    private void StartHandoffBridge()
    {
        if (_handoffStarted)
            return;
        _handoffStarted = true;
        Program.StartHandoff(HandleHandoffEnqueueAsync);
        try
        {
            Directory.CreateDirectory(LocalHandoff.InboxDir);
        }
        catch
        {
        }
        _handoffTimer.Start();
        _ = DrainHandoffInboxAsync();
        _ = ApplyPendingCliEnqueueAsync();
    }

    private void StopHandoffBridge()
    {
        if (!_handoffStarted)
            return;
        _handoffStarted = false;
        _handoffTimer.Stop();
        Program.StopHandoff();
    }

    private static string AddrOf(string? item)
    {
        if (string.IsNullOrWhiteSpace(item)) return "";
        int sp = item.IndexOf(' ');
        return (sp < 0 ? item : item[..sp]).Trim();
    }

    /// <summary>
    /// Compact view (like pkg-viewer): the whole app shrinks to a small
    /// window showing only connection status + ETA + the send queue.
    /// Header, toolbar, status bar and the games library are hidden.
    /// </summary>
    private double _savedW = 1200, _savedH = 700;
    private WindowState _savedState = WindowState.Normal;
    private bool _compact;

    private void SetCompact(bool on)
    {
        // Guard: ignore redundant calls (e.g. double events) so the saved
        // size is never overwritten by the compact size itself.
        if (_compact == on)
            return;
        _compact = on;
        var compact = this.FindControl<Border>("CompactBar");
        var header = this.FindControl<Border>("HeaderBar");
        var toolbar = this.FindControl<Border>("ToolbarBar");
        var status = this.FindControl<Border>("StatusBar");
        var games = this.FindControl<Border>("GamesPanel");
        var queue = this.FindControl<Border>("QueuePanel");
        if (compact == null || games == null || queue == null)
            return;
        compact.IsVisible = on;
        if (header != null) header.IsVisible = !on;
        if (toolbar != null) toolbar.IsVisible = !on;
        if (status != null) status.IsVisible = !on;
        games.IsVisible = !on;
        Grid.SetColumn(queue, on ? 0 : 1);
        Grid.SetColumnSpan(queue, on ? 2 : 1);
        queue.Margin = on ? new Thickness(0) : new Thickness(12, 0, 0, 0);
        if (TopLevel.GetTopLevel(this) is Window w)
        {
            if (on)
            {
                _savedW = w.Width;
                _savedH = w.Height;
                _savedState = w.WindowState;
                w.WindowState = WindowState.Normal;
                w.MinWidth = 360;
                w.MinHeight = 240;
                w.Width = 470;
                w.Height = 520;
            }
            else
            {
                w.MinWidth = 1140;
                w.MinHeight = 560;
                double tw = Math.Max(_savedW, 1140);
                double th = Math.Max(_savedH, 560);
                var ws = _savedState;
                // Restore after the expand layout settles: resizing in the
                // same tick as the visibility changes sometimes gets
                // swallowed, leaving the window stuck small.
                Dispatcher.UIThread.Post(() =>
                {
                    w.MinWidth = 1140;
                    w.MinHeight = 560;
                    w.WindowState = ws;
                    if (ws == WindowState.Normal)
                    {
                        w.Width = tw;
                        w.Height = th;
                    }
                });
            }
        }
    }

    private void RefreshPcIps(string? selectForPs)
    {
        _m.PcIps.Clear();
        foreach (var n in _nets)
            _m.PcIps.Add($"{n.Address}  ({n.InterfaceName} /{n.PrefixLength})");
        var box = this.FindControl<ComboBox>("PcIpBox");
        box.ItemsSource = _m.PcIps;
        string? best = LoopDPI.Core.NetDiscovery.BestPcIpFor(_nets, selectForPs);
        if (!string.IsNullOrEmpty(best))
        {
            _m.PcIp = best;
            for (int i = 0; i < _m.PcIps.Count; i++)
                if (AddrOf(_m.PcIps[i]) == best) { box.SelectedIndex = i; break; }
        }
        else if (_m.PcIps.Count > 0 && box.SelectedIndex < 0)
        {
            box.SelectedIndex = 0;
            _m.PcIp = AddrOf(_m.PcIps[0]);
        }
    }

    /// <summary>
    /// Startup auto-detect (no manual search): saved address first, then
    /// beacon+sweep. If a console answers at a DIFFERENT address, offer
    /// to switch — like the original sender did.
    /// </summary>
    private async Task AutoDetectAsync(bool forceScan = false)
    {
        if (_detecting)
            return;
        _detecting = true;
        try
        {
            _nets = LoopDPI.Core.NetDiscovery.GetLanNetworks();
            RefreshPcIps(selectForPs: _m.PsIp);
            if (_nets.Count == 0)
            {
                Post(() => _m.Status = "No network adapter — check cable/Wi-Fi.");
                return;
            }
            string saved = (_m.PsIp ?? "").Trim();
            if (!forceScan && !string.IsNullOrEmpty(saved))
            {
                var (savedOk, _, _) = await LoopDPI.Core.NetDiscovery.ProbeConsoleAsync(saved);
                if (savedOk)
                {
                    Post(() => _m.Status = $"Connected to {saved} — pick games and press Send PKG.");
                    return;
                }
            }
            Post(() => _m.Status = "Looking for console…");
            var prog = new Progress<string>(s => Post(() => _m.Status = s));
            var found = await LoopDPI.Core.NetDiscovery.FindConsolesAsync(
                _nets, TimeSpan.FromSeconds(4),
                p => ((System.IProgress<string>)prog).Report(p));
            var verified = found.Where(c => c.Source is "beacon" or "sweep"
                || c.Source.StartsWith("ps4-", StringComparison.Ordinal)).ToList();
            if (verified.Any(c => c.Ip == saved))
            {
                Post(() => _m.Status = $"Connected to {saved} — pick games and press Send PKG.");
                return;
            }
            if (verified.Count == 0)
            {
                Post(() => _m.Status = string.IsNullOrEmpty(saved)
                    ? "No console on the LAN — press Send receiver (PS5) or start RPI / GoldHEN (PS4)."
                    : $"No console at {saved} — check PS5 receiver or PS4 RPI / GoldHEN, then retry.");
                return;
            }
            var pick = verified[0];
            var owner = Top as Window;
            if (owner == null)
                return;
            var dlg = new SwitchDialog(string.IsNullOrEmpty(saved) ? "(none)" : saved, pick.Ip, pick.Source);
            await dlg.ShowDialog(owner);
            if (dlg.Switch)
            {
                ApplyConsole(pick);
                _m.Status = $"Connected to {pick.Ip} — pick games and press Send PKG.";
            }
            else
            {
                _m.Status = $"Kept {saved}.";
            }
        }
        finally
        {
            _detecting = false;
            _ = LiveProbeAsync();
        }
    }

    private void ApplyConsole(LoopDPI.Core.ConsoleFound c)
    {
        _m.PsIp = c.Ip;
        string? pc = LoopDPI.Core.NetDiscovery.BestPcIpFor(_nets, c.Ip);
        if (!string.IsNullOrEmpty(pc))
            _m.PcIp = pc;
        RefreshPcIps(selectForPs: _m.PsIp);
        var keep = AppSettings.Load();
        keep.PsIp = _m.PsIp;
        keep.PcIp = _m.PcIp;
        keep.Save();
        _ = LiveProbeAsync();
    }

    /// <summary>"Send receiver" stays the white primary action in every state:
    /// a dark ghost button looked disabled and hid the action from new users.</summary>
    private void StyleReceiverButton(bool connected)
    {
        var b = this.FindControl<Button>("BtnSendElf");
        if (b == null)
            return;
        b.Classes.Remove("ghost");
    }

    /// <summary>Live status dot: green connected, red not connected, gray no network.</summary>
    private async Task LiveProbeAsync()
    {
        if (_liveBusy || _detecting)
            return;
        // Refresh the share button too (Serving… falls back to Shared ✓).
        Post(UpdateShareLabel);
        var dot = this.FindControl<TextBlock>("TestResultText");
        if (_nets.Count == 0)
        {
            Post(() =>
            {
                _m.TestResult = "○ No network";
                dot.Foreground = new SolidColorBrush(Color.Parse("#A1A1AA"));
                StyleReceiverButton(false);
            });
            return;
        }
        string ps = (_m.PsIp ?? "").Trim();
        if (string.IsNullOrEmpty(ps))
        {
            Post(() =>
            {
                _m.TestResult = "● Not connected";
                dot.Foreground = new SolidColorBrush(Color.Parse("#F87171"));
                StyleReceiverButton(false);
            });
            return;
        }
        _liveBusy = true;
        try
        {
            var (apiOk, busy) = await LoopDPI.Core.NetDiscovery.ProbeAsync(ps);
            string ps4mode = "offline";
            if (!apiOk)
            {
                // No receiver — but a PS4 (RPI/GoldHEN) also installs
                // fine; detect it so the dot isn't red while pushes work.
                ps4mode = await LoopDPI.Core.Ps4Installer.DetectAsync(ps);
            }
            Post(() =>
            {
                if (!apiOk && ps4mode == "offline")
                {
                    _m.TestResult = "● Not connected";
                    dot.Foreground = new SolidColorBrush(Color.Parse("#F87171"));
                    StyleReceiverButton(false);
                }
                else if (!apiOk)
                {
                    _m.TestResult = $"● Connected (PS4 {ps4mode})";
                    dot.Foreground = new SolidColorBrush(Color.Parse("#4FD1A1"));
                    StyleReceiverButton(true);
                }
                else
                {
                    _m.TestResult = busy == true ? "● Connected (busy)" : "● Connected";
                    dot.Foreground = new SolidColorBrush(Color.Parse("#4FD1A1"));
                    StyleReceiverButton(true);
                }
            });
        }
        finally { _liveBusy = false; }
    }

    private void OnCardLinkClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (e.Source is not Button { DataContext: GameItem g } btn || string.IsNullOrEmpty(g.FamilyKey))
            return;
        if (btn.Name == "LinkBtn")
        {
            // Toggle family view: click again to go back to the full library.
            _category = "All";
            _familyFilterKey = "";
            _familyFilterTitle = "";
            _m.Search = _m.Search == g.FamilyKey ? "" : g.FamilyKey;
            UpdateCategoryUi();
            ImmediateFilter();
            e.Handled = true;
        }
        else if (btn.Name is "CardUpdatesBtn" or "CardDlcBtn")
        {
            // Direct path from a base-game card into its Updates / DLC section.
            SetCategory(btn.Name == "CardUpdatesBtn" ? "Updates" : "DLC", g.FamilyKey, g.Title);
            e.Handled = true;
        }
    }

    private void OnDlcFolderClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (e.Source is Button { Name: "OpenDlcFolderBtn", DataContext: DlcFolderItem f } &&
            !string.IsNullOrEmpty(f.FamilyKey))
        {
            SetCategory("DLC", f.FamilyKey, f.Title);
            e.Handled = true;
        }
    }

    private void SetCategory(string cat, string familyKey = "", string familyTitle = "")
    {
        _category = cat;
        _familyFilterKey = familyKey ?? "";
        _familyFilterTitle = familyTitle ?? "";
        UpdateCategoryUi();
        ApplyFilter();
    }

    private void UpdateCategoryUi()
    {
        foreach (var (name, cat) in new[]
        {
            ("BtnCatAll", "All"), ("BtnCatGames", "Games"), ("BtnCatUpdates", "Updates"),
            ("BtnCatDlc", "DLC"), ("BtnCatImages", "Images"),
        })
        {
            var b = this.FindControl<Button>(name);
            if (b != null)
                b.Classes.Set("ghost", !string.Equals(cat, _category, StringComparison.OrdinalIgnoreCase));
        }
        bool drill = _familyFilterKey.Length > 0;
        _m.ShowDrill = drill;
        if (drill)
        {
            string fam = string.IsNullOrWhiteSpace(_familyFilterTitle) ? _familyFilterKey : _familyFilterTitle;
            string sec = _category == "DLC" ? "DLC folder" : _category == "Updates" ? "Updates" : _category;
            _m.DrillLabel = $"{fam} — {sec}";
        }
    }

    // ── Right-click context menus (library cards + send queue rows) ──────────
    private ContextMenu? _gameMenu, _queueMenu;
    private GameItem? _ctxGame;
    private readonly List<GameItem> _ctxPicked = new();
    private QueueItem? _ctxRow;

    private static SolidColorBrush CtxBrush(string hex) => new(Color.Parse(hex));

    private static MenuItem CtxHeader(string titleText, string pathText)
    {
        var title = new TextBlock
        {
            Text = titleText,
            FontWeight = FontWeight.SemiBold,
            FontSize = 12.5,
            Foreground = CtxBrush("#F4F4F5"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 320,
        };
        var path = new TextBlock
        {
            Text = pathText,
            FontSize = 10.5,
            Foreground = CtxBrush("#8A8A93"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 320,
        };
        ToolTip.SetTip(path, pathText);
        var header = new MenuItem
        {
            IsEnabled = false,
            Header = new StackPanel { Spacing = 2, Children = { title, path } },
        };
        header.Classes.Add("ctxHeader");
        return header;
    }

    private static MenuItem CtxAction(string header, Action click, bool primary = false)
    {
        var item = new MenuItem { Header = header };
        if (primary) item.Classes.Add("ctxPrimary");
        item.Click += (_, _) => click();
        return item;
    }

    private void SetupContextMenus()
    {
        // Library cards: one shared menu attached to the list (opens at the pointer).
        var gm = new ContextMenu { Placement = PlacementMode.Pointer };
        gm.Opening += (_, e) =>
        {
            if (_ctxGame == null || _ctxPicked.Count == 0) { e.Cancel = true; return; }
            PopulateGameMenu();
        };
        _gameMenu = gm;
        var gamesList = this.FindControl<ListBox>("GamesList");
        gamesList.ContextMenu = gm;
        gamesList.AddHandler(Control.ContextRequestedEvent, OnGamesContextRequested, RoutingStrategies.Tunnel);

        // Queue rows: same header + location/copy actions, plus reinstall/remove.
        var qm = new ContextMenu { Placement = PlacementMode.Pointer };
        qm.Opening += (_, e) =>
        {
            if (_ctxRow?.Game == null) { e.Cancel = true; return; }
            PopulateQueueMenu();
        };
        _queueMenu = qm;
        var queueList = this.FindControl<ListBox>("QueueList");
        queueList.ContextMenu = qm;
        queueList.AddHandler(Control.ContextRequestedEvent, OnQueueContextRequested, RoutingStrategies.Tunnel);
    }

    private void OnGamesContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        // Right-clicking empty list space: no target -> suppress the menu.
        if (e.Source is not Control src || src.DataContext is not GameItem g)
        {
            _ctxGame = null;
            _ctxPicked.Clear();
            e.Handled = true;
            return;
        }
        // Right-clicking a card outside the selection selects just that card;
        // right-clicking inside a multi-selection keeps it so actions apply to all.
        var box = GamesBox;
        var sel = box.SelectedItems;
        if (sel == null || !sel.Contains(g))
        {
            sel?.Clear();
            sel?.Add(g);
        }
        _ctxGame = g;
        _ctxPicked.Clear();
        if (sel != null)
            foreach (var s in sel.OfType<GameItem>())
                _ctxPicked.Add(s);
        if (_ctxPicked.Count == 0)
            _ctxPicked.Add(g);
    }

    private void OnQueueContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Source is Control src && src.DataContext is QueueItem { Game: not null } row)
        {
            _ctxRow = row;
            return;
        }
        _ctxRow = null;
        e.Handled = true;
    }

    private void PopulateGameMenu()
    {
        var menu = _gameMenu;
        var g = _ctxGame;
        if (menu == null || g == null) return;
        var picked = _ctxPicked.Count > 0 ? _ctxPicked.ToList() : new List<GameItem> { g };
        bool multi = picked.Count > 1;
        var pkgs = picked.Where(IsPkg).ToList();
        var imgs = picked.Where(x => x.Role == "Image").ToList();

        menu.Items.Clear();
        menu.Items.Add(CtxHeader(multi ? $"{picked.Count} items selected" : g.Title, g.Path));
        menu.Items.Add(new Separator());

        // Primary actions (same behaviour as double-click / toolbar buttons).
        if (pkgs.Count > 0)
            menu.Items.Add(CtxAction(pkgs.Count > 1 ? $"Send {pkgs.Count} PKGs to console" : "Send PKG",
                () => EnqueueGames(pkgs), primary: true));
        if (imgs.Count > 0)
            menu.Items.Add(CtxAction(imgs.Count > 1 ? $"Copy {imgs.Count} images to PS5" : "Copy images to PS5",
                () => _ = CopyImagesAsync(imgs), primary: true));

        menu.Items.Add(new Separator());
        menu.Items.Add(CtxAction("Open file location", () => ShowInExplorer(g.Path)));
        if (multi)
        {
            menu.Items.Add(CtxAction($"Copy {picked.Count} paths", () =>
                _ = CopyLinesAsync(picked.Select(x => x.Path), "Path", "paths")));
            menu.Items.Add(CtxAction($"Copy {picked.Count} file names", () =>
                _ = CopyLinesAsync(picked.Select(x => Path.GetFileName(x.Path)), "File name", "file names")));
        }
        else
        {
            menu.Items.Add(CtxAction("Copy path", () => _ = CopyTextAsync(g.Path, "Path")));
            menu.Items.Add(CtxAction("Copy file name", () => _ = CopyTextAsync(Path.GetFileName(g.Path), "File name")));
            if (!string.IsNullOrWhiteSpace(g.TitleId))
                menu.Items.Add(CtxAction("Copy title ID", () => _ = CopyTextAsync(g.TitleId, "Title ID")));
        }

        if (!multi && g.HasFamily && !string.IsNullOrEmpty(g.FamilyKey))
        {
            bool showingFamily = _m.Search == g.FamilyKey;
            menu.Items.Add(new Separator());
            menu.Items.Add(CtxAction(
                showingFamily ? "Show all games" : $"Show updates & DLC ({g.FamilyCount})",
                () =>
                {
                    _m.Search = showingFamily ? "" : g.FamilyKey;
                    ImmediateFilter();
                }));
        }
    }

    private void PopulateQueueMenu()
    {
        var menu = _queueMenu;
        var row = _ctxRow;
        if (menu == null || row?.Game == null) return;
        var g = row.Game;

        menu.Items.Clear();
        menu.Items.Add(CtxHeader(g.Title, g.Path));
        menu.Items.Add(new Separator());
        menu.Items.Add(CtxAction("Open file location", () => ShowInExplorer(g.Path)));
        menu.Items.Add(CtxAction("Copy path", () => _ = CopyTextAsync(g.Path, "Path")));
        menu.Items.Add(CtxAction("Copy file name", () => _ = CopyTextAsync(Path.GetFileName(g.Path), "File name")));
        if (row.CanResend)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(CtxAction("Reinstall (send again)", () => ResendRow(row), primary: true));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(CtxAction("Remove from queue", () => RemoveRow(row)));
    }

    /// <summary>Open Explorer with the file selected (or its folder if missing).</summary>
    private void ShowInExplorer(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) { _m.Status = "No file path for this item."; return; }
            string full = Path.GetFullPath(path);
            if (File.Exists(full))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
                _m.Status = "Opened in Explorer: " + Path.GetFileName(full);
            }
            else if (Directory.Exists(full))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{full}\"") { UseShellExecute = true });
                _m.Status = "Opened in Explorer: " + full;
            }
            else
            {
                string? dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                    _m.Status = "File is missing — opened its folder: " + dir;
                }
                else
                    _m.Status = "File not found: " + full;
            }
        }
        catch (Exception ex)
        {
            _m.Status = "Could not open Explorer: " + Short(ex.Message);
        }
    }

    private async Task CopyTextAsync(string text, string what)
    {
        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip == null) { _m.Status = "Clipboard is not available."; return; }
            await clip.SetTextAsync(text ?? "");
            _m.Status = $"{what} copied.";
        }
        catch (Exception ex)
        {
            _m.Status = "Copy failed: " + Short(ex.Message);
        }
    }

    private async Task CopyLinesAsync(IEnumerable<string> lines, string one, string many)
    {
        var list = lines.Where(s => !string.IsNullOrEmpty(s)).ToList();
        if (list.Count == 0) { _m.Status = "Nothing to copy."; return; }
        await CopyTextAsync(string.Join(Environment.NewLine, list), list.Count > 1 ? $"{list.Count} {many}" : one);
    }

    private void OnQueueButtonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)    {
        if (e.Source is Button { DataContext: QueueItem qi } btn)
        {
                switch (btn.Name)
                {
                    case "BtnUp": MoveRow(qi, -1); break;
                    case "BtnDown": MoveRow(qi, +1); break;
                    case "BtnRemove": RemoveRow(qi); break;
                    case "BtnPause": TogglePause(qi); break;
                    case "BtnRetry": ResendRow(qi); break;
                    default: ResumeRow(qi); break;
                }
        }
    }

    /// <summary>
    /// Reorder a still-queued (not yet pushed) row. Active/sent rows are
    /// locked: the console already owns their order. Called on UI thread.
    /// </summary>
    private void MoveRow(QueueItem row, int dir)
    {
        lock (_runLock)
        {
            if (!_runQueue.Contains(row))
            {
                Post(() => _m.Status = "Only queued items can be reordered (this one is already on the console).");
                return;
            }
            int i = _m.Queue.IndexOf(row);
            int j = i + dir;
            while (j >= 0 && j < _m.Queue.Count && !_runQueue.Contains(_m.Queue[j]))
                j += dir;
            if (j < 0 || j >= _m.Queue.Count)
                return;
            _m.Queue.Move(i, j);
            // Mirror the order into the pending list.
            _runQueue.Remove(row);
            int pos = 0;
            foreach (var q in _m.Queue)
            {
                if (q == row)
                    break;
                if (_runQueue.Contains(q))
                    pos++;
            }
            _runQueue.Insert(Math.Min(pos, _runQueue.Count), row);
        }
        UpdateQueueLabel();
    }

    /// <summary>
    /// Remove one row: queued -> just drops out; active download -> its URL
    /// is revoked (console errors out) and the row stays as resumable;
    /// sent/failed -> row removed.
    /// </summary>
    private void RemoveRow(QueueItem row)
    {
        // Web/console-initiated pull: revoke the URL so the console stops.
        if (_consoleRowIds.TryGetValue(row, out var consoleId))
        {
            _server?.Revoke(consoleId);
            Post(() =>
            {
                _m.Queue.Remove(row);
                UpdateQueueLabel();
                _m.Status = "Stopped serving the console web download.";
            });
            return;
        }
        // Copy rows live on the receiver: only /api/pull/cancel actually
        // stops the bytes. Dropping the row alone left the console
        // downloading with nobody watching. (Cancel also unpauses.)
        if (row.State == "copying")
        {
            _copyStop = true;
            _ = LoopDPI.Core.ConsoleClient.PullCancelAsync(_m.PsIp);
            Post(() =>
            {
                _m.Queue.Remove(row);
                UpdateQueueLabel();
                _m.Status = "Copy cancelled on the console — partial kept, Copy again to resume.";
            });
            return;
        }
        string? revokeId = null;
        bool wasPending;
        lock (_runLock)
        {
            wasPending = _runQueue.Remove(row);
            if (wasPending)
            {
                _speedSamples.Remove(row);
                _stallSince.Remove(row);
            }
            else if (_activeIds.TryGetValue(row, out var id))
            {
                revokeId = id;
                _activeIds.Remove(row);
                _activeIdle.Remove(row);
                _activeSince.Remove(row);
                _speedSamples.Remove(row);
                _stallSince.Remove(row);
            }
        }
        if (wasPending)
        {
            Post(() =>
            {
                _m.Queue.Remove(row);
                UpdateQueueLabel();
                _m.Status = "Removed from queue.";
            });
            return;
        }
        if (revokeId != null)
            _server?.Revoke(revokeId);
        Post(() =>
        {
            if (revokeId != null)
            {
                row.State = "failed";
                row.Message = "cancelled";
                row.CanResume = true;
                _m.Status = "Cancelled — resume it from its row to re-queue.";
            }
            else
            {
                _m.Queue.Remove(row);
            }
            UpdateQueueLabel();
        });
    }

    /// <summary>
    /// Per-row pause/start. Pausing a still-queued row just parks it (the
    /// worker skips it); pausing an active download revokes its URL like a
    /// cancel, so the row stays resumable. Starting re-queues or resumes it
    /// and wakes the worker if it went idle.
    /// Called on UI thread.
    /// </summary>
    private void TogglePause(QueueItem row)
    {
        // Copy rows pause the receiver's pull worker, not the install queue.
        if (row.State == "copying")
        {
            ToggleCopyPause(row);
            return;
        }
        bool startWorker = false;
        lock (_runLock)
        {
            if (!row.IsPaused)
            {
                row.IsPaused = true;
                if (_activeIds.TryGetValue(row, out var id))
                {
                    _server?.Revoke(id);
                    _activeIds.Remove(row);
                    _activeIdle.Remove(row);
                    _activeSince.Remove(row);
                    _speedSamples.Remove(row);
                _stallSince.Remove(row);
                    row.CanResume = true;
                }
                Post(() => row.Message = "paused");
            }
            else
            {
                row.IsPaused = false;
                if (_runQueue.Contains(row))
                {
                    Post(() => row.Message = "waiting…");
                }
                else if (row.CanResume && row.Game != null &&
                         _pathIds.ContainsKey(row.Game.Path))
                {
                    // Was mid-transfer when paused: resume it (same URL).
                    ResumeRow(row); // re-entrant lock, restarts worker if needed
                }
                else
                {
                    Post(() => row.Message = "waiting…");
                }
                if (!_running)
                {
                    _running = true;
                    startWorker = true;
                }
            }
        }
        if (startWorker)
            _ = RunQueueAsync();
    }

    /// <summary>
    /// Pause/start a copy row: flips the receiver's pull-paused flag.
    /// The poll loop keeps reporting (frozen bytes) until resume.
    /// Called on UI thread.
    /// </summary>
    private async void ToggleCopyPause(QueueItem row)
    {
        bool paused = !row.IsPaused;
        if (await LoopDPI.Core.ConsoleClient.PullPauseAsync(_m.PsIp, paused))
        {
            row.IsPaused = paused;
            row.Message = paused ? "paused" : "copying…";
        }
        else
        {
            _m.Status = "Pause signal failed — is the receiver reachable?";
        }
    }

    /// <summary>
    /// Resume a stopped/failed-download row WITHOUT a new push: the same URL
    /// is served again (counter kept), so the console continues from its last
    /// byte — resume it from the console Downloads.
    /// </summary>
    private void ResumeRow(QueueItem row)
    {
        if (row.Game == null)
            return;
        string id;
        lock (_runLock)
        {
            if (!_pathIds.TryGetValue(row.Game.Path, out id!))
                return;
            _activeIds[row] = id;
            _activeIdle[row] = 0;
            _activeSince[row] = DateTime.UtcNow;
            row.CanResume = false;
            if (!_running)
            {
                _running = true;
                _ = RunQueueAsync();
            }
        }
        _server?.Unrevoke(id);
        Post(() =>
        {
            row.IsPaused = false;
            row.State = "sending";
            row.Message = "resuming… (resume it on the console too)";
            UpdateQueueLabel();
        });
    }

    /// <summary>
    /// The single global queue switch: pauses everything (resumable) or
    /// resumes everything. Per-row ⏸ still exists; failed rows keep their
    /// own ⟳ Retry. Replaces the old Stop + Resume-all pair.
    /// Called on UI thread.
    /// </summary>
    private void TogglePauseAll()
    {
        bool anyRunning = _m.Queue.Any(q => !q.IsSent && !q.IsPaused &&
            q.State is "queued" or "sending" or "copying");
        if (anyRunning)
        {
            // Pause everything, row by row (same resumable path as ⏸).
            foreach (var q in _m.Queue.ToList())
            {
                if (!q.IsSent && !q.IsPaused &&
                    q.State is "queued" or "sending" or "copying")
                    TogglePause(q);
            }
            _m.Status = "Paused — press ▶ Resume all to continue.";
        }
        else
        {
            // Resume everything: unpause, requeue orphans, wake the worker.
            bool startWorker = false;
            lock (_runLock)
            {
                    _copyStop = false;
                foreach (var q in _m.Queue)
                {
                    if (q.IsSent)
                        continue;
                    bool wasCopyPaused = q.State == "copying" && q.IsPaused;
                    q.IsPaused = false;
                    if (q.State is "queued" or "sending")
                    {
                        if (!_runQueue.Contains(q) && !_activeIds.ContainsKey(q))
                            _runQueue.Add(q);
                        if (q.State == "sending")
                        {
                            q.State = "queued";
                            q.Message = "waiting…";
                        }
                    }
                    if (wasCopyPaused)
                    {
                        q.Message = "copying…";
                        _ = LoopDPI.Core.ConsoleClient.PullPauseAsync(_m.PsIp, false);
                    }
                }
                if (!_running)
                {
                    _running = true;
                    startWorker = true;
                }
            }
            if (startWorker)
                _ = RunQueueAsync();
            _m.Status = "Resuming…";
        }
        UpdateQueueLabel();
    }

    /// <summary>
    /// Reinstall of a failed row: straight to the FRONT of the queue with a
    /// fresh served counter (PushOneAsync zeroes it), so it is the next
    /// thing pushed. Called on UI thread.
    /// </summary>
    private void ResendRow(QueueItem row)
    {
        if (row.Game == null || row.State != "failed")
            return;
        bool startWorker = false;
        lock (_runLock)
        {
            _runQueue.Remove(row);
            _runQueue.Insert(0, row);
            if (!_running)
            {
                _running = true;
                startWorker = true;
            }
        }
        if (startWorker)
            _ = RunQueueAsync();
        row.IsPaused = false;
        row.State = "queued";
        row.Message = "waiting… (retrying next)";
        row.Percent = 0;
        row.Speed = "";
        row.CanResume = false;
        UpdateQueueLabel();
    }

    private TopLevel Top => TopLevel.GetTopLevel(this)!;

    private void Post(Action a) => Dispatcher.UIThread.Post(a);

    private async Task AddDriveAsync()
    {
        var owner = Top as Window;
        if (owner == null)
            return;
        var dlg = new DrivePickerWindow(_roots);
        var picked = await dlg.ShowDialog<List<string>?>(owner);
        if (picked == null)
            return; // cancelled
        var pickedSet = new HashSet<string>(picked, StringComparer.OrdinalIgnoreCase);
        // Replace drive roots with the dialog result, keep folder roots.
        var next = _roots.Where(r => !IsDriveRoot(r)).ToList();
        foreach (var p in picked)
        {
            if (!next.Contains(p, StringComparer.OrdinalIgnoreCase))
                next.Add(p);
        }
        _roots = next;
        LibraryScanner.SaveRoots(_roots);
        // Drives only — folder results already on screen stay untouched.
        await ScanAsync(picked, merge: true);
    }

    private static bool IsDriveRoot(string path)
    {
        try
        {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            return full.Length == 2 && full[1] == ':'; // e.g. "E:"
        }
        catch
        {
            return false;
        }
    }

    private async Task AddFolderAsync(string title)
    {
        var storage = Top.StorageProvider;
        var opts = new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
        };
        // Reopen where the last pick happened (its parent folder) so big
        // trees don't have to be scrolled through again (issue #18).
        try
        {
            string? last = AppSettings.Load().LastPickFolder;
            if (!string.IsNullOrEmpty(last) && Directory.Exists(last))
            {
                var start = await storage.TryGetFolderFromPathAsync(last);
                if (start != null)
                    opts.SuggestedStartLocation = start;
            }
        }
        catch
        {
        }
        var folders = await storage.OpenFolderPickerAsync(opts);
        var added = new List<string>();
        foreach (var f in folders)
        {
            string p = f.Path.LocalPath;
            if (Directory.Exists(p) && !_roots.Contains(p, StringComparer.OrdinalIgnoreCase))
            {
                _roots.Add(p);
                added.Add(p);
            }
        }
        // Remember the browsing location (parent of the last pick) even
        // when the folder was already in the list.
        if (folders.Count > 0)
        {
            try
            {
                string last = folders[^1].Path.LocalPath;
                string? where = Directory.GetParent(last)?.FullName ?? last;
                if (Directory.Exists(where))
                {
                    var keep = AppSettings.Load();
                    keep.LastPickFolder = where;
                    keep.Save();
                }
            }
            catch
            {
            }
        }
        if (added.Count > 0)
        {
            LibraryScanner.SaveRoots(_roots);
            // New folders only — drive results already on screen stay untouched.
            await ScanAsync(added, merge: true);
        }
    }

    private static readonly HashSet<string> DropExts = new(StringComparer.OrdinalIgnoreCase)
        { ".pkg", ".exfat", ".ffpfsc", ".ffpkg" };

    /// <summary>
    /// Drag &amp; drop: loose .pkg files go STRAIGHT to the install queue
    /// (parsed + enqueued, never added to the library or scan roots).
    /// Folders still become library scan roots as before.
    /// </summary>
    private async Task DropAsync(DragEventArgs e)
    {
        var files = e.Data.GetFiles()?.ToList();
        if (files == null || files.Count == 0)
            return;
        var added = new List<string>();
        var loosePkgs = new List<string>();
        foreach (var f in files)
        {
            string p = f.Path.LocalPath;
            if (Directory.Exists(p))
            {
                if (!_roots.Contains(p, StringComparer.OrdinalIgnoreCase))
                {
                    _roots.Add(p);
                    added.Add(p);
                }
            }
            else if (File.Exists(p) && Path.GetExtension(p).Equals(".pkg", StringComparison.OrdinalIgnoreCase))
            {
                loosePkgs.Add(p);
            }
        }
        if (added.Count > 0)
        {
            LibraryScanner.SaveRoots(_roots);
            await ScanAsync(added, merge: true);
        }
        if (loosePkgs.Count > 0)
        {
            _m.Status = $"Reading {loosePkgs.Count} dropped PKG(s)…";
            var items = await Task.Run(() =>
            {
                var list = new List<GameItem>();
                foreach (var p in loosePkgs)
                {
                    try
                    {
                        var info = LoopDPI.Core.GameReader.Read(p);
                        if (info == null)
                            continue;
                        list.Add(ToGameItem(p, info));
                    }
                    catch
                    {
                    }
                }
                return list;
            });
            if (items.Count > 0)
                EnqueueGames(items);
            else
                _m.Status = "Could not read the dropped PKG(s).";
        }
        else if (added.Count == 0)
        {
            _m.Status = "Drop .pkg files (they go straight to the queue) or game folders.";
        }
    }

    /// <summary>Build a queue-ready GameItem from a parsed file (shared with library merge).</summary>
    private GameItem ToGameItem(string path, LoopDPI.Core.PkgInfo info)
    {
        string gid = !string.IsNullOrWhiteSpace(info.TitleId) ? info.TitleId : info.ContentId;
        string gver = string.IsNullOrWhiteSpace(info.Version) ? "" : " • v" + info.Version.TrimStart('v', 'V');
        string fmt = string.IsNullOrEmpty(info.Format) ? "pkg" : info.Format;
        string role = fmt != "pkg" ? "Image"
            : info.IsDlc ? "DLC"
            : info.ContentType.Equals("gp", StringComparison.OrdinalIgnoreCase) ? "Patch"
            : "Game";
        string meta = gid + gver + (role == "Game" ? "" : " • " + role);
        return new GameItem
        {
            Path = path,
            Title = string.IsNullOrWhiteSpace(info.Title) ? Path.GetFileName(path) : info.Title,
            Meta = meta,
            SizeText = Program.FormatSize(info.PackageSize),
            SizeBytes = info.PackageSize,
            Platform = info.Format == "pkg"
                ? (string.IsNullOrWhiteSpace(info.Platform) ? "PKG" : info.Platform)
                : $"{(string.IsNullOrWhiteSpace(info.Platform) ? "PS5" : info.Platform)} • {info.Format}",
            Format = fmt,
            FormatLabel = fmt.ToUpperInvariant(),
            IsFolder = info.IsFolder,
            ContentId = info.ContentId,
            TitleId = info.TitleId ?? "",
            Version = (info.Version ?? "").TrimStart('v', 'V'),
            Cover = info.Cover,
            HasCover = info.Cover != null,
            IconData = info.IconData,
            IsPs5 = (info.Platform ?? "").StartsWith("PS5"),
            IsPs4 = (info.Platform ?? "").StartsWith("PS4"),
            IsDlc = info.IsDlc,
            FamilyKey = FamilyKeyOf(info, path),
            Role = role,
            CardRadius = new CornerRadius(2),
            ImageRadius = new CornerRadius((info.Platform ?? "").StartsWith("PS5") ? 13 : 9),
        };
    }

    /// <summary>
    /// The Scan button: added folders only, never drives. Replaces the list.
    /// </summary>
    private async Task ScanFoldersAsync()
    {
        var folders = _roots.Where(r => !IsDriveRoot(r)).ToList();
        if (folders.Count == 0)
        {
            _m.Status = _roots.Count == 0
                ? "Add a folder or drives first."
                : "No folders added — Scan covers + Add folder paths only (drives: Scan drives…).";
            return;
        }
        await ScanAsync(folders, merge: false);
    }

    /// <summary>
    /// Fresh start (issue #21): drop every cached game AND all scan roots.
    /// Files on disk are untouched; the send queue keeps running - only the
    /// library view + cache are wiped.
    /// </summary>
    private async Task ClearLibraryAsync()
    {
        var owner = Top as Window;
        if (owner == null)
            return;
        if (_m.IsBusy)
        {
            _m.Status = "Wait for the current scan to finish before clearing the library.";
            return;
        }
        int entries = _all.Count;
        if (entries == 0 && _roots.Count == 0)
        {
            _m.Status = "Library is already empty - use Scan drives. or + Add folder to build it.";
            return;
        }
        var folders = _roots.Where(r => !IsDriveRoot(r)).ToList();
        var drives = _roots.Where(IsDriveRoot).ToList();
        string rootsText = folders.Count == 0 && drives.Count == 0
            ? "no scan folders or drives"
            : $"{folders.Count} folder(s) / {drives.Count} drive(s)";
        var dlg = new ConfirmDialog(
            "Clear library",
            "Clear the library for a fresh start?",
            $"Removes all {entries} cached entr{(entries == 1 ? "y" : "ies")} and {rootsText} from the list.\n" +
            "Files on disk are untouched and the send queue keeps running.\n" +
            "Rebuild the list later with Add folder or Scan drives.",
            "Clear library");
        await dlg.ShowDialog(owner);
        if (!dlg.Confirmed)
            return;

        _searchTimer.Stop();
        _roots.Clear();
        _all.Clear();
        _ctxGame = null;
        _ctxPicked.Clear();
        _ctxRow = null;
        _category = "All";
        _familyFilterKey = "";
        _familyFilterTitle = "";
        LibraryScanner.ClearCache();
        _m.Search = "";
        _m.ShowDrill = false;
        _m.ShowDlcFolders = false;
        _m.DlcFolders.Clear();
        BumpLibraryVersion();
        var platformBox = this.FindControl<ComboBox>("PlatformBox");
        if (platformBox != null)
            platformBox.SelectedIndex = 0; // back to All platforms
        UpdateCategoryUi();
        ImmediateFilter();
        _m.Status = "Library cleared - add a folder or scan drives for a fresh start.";
    }

    /// <summary>
    /// Scan an explicit root set. merge=false replaces the list (Scan
    /// button); merge=true upserts by path (drives/folders added later).
    /// PKG files only - images/folders stay out of the list.
    /// </summary>
    private async Task ScanAsync(List<string> roots, bool merge)
    {
        if (_m.IsBusy)
            return;
        _m.IsBusy = true;
        _m.Status = roots.Count == 0 ? "Add a folder or drives first." : "Scanning…";
        try
        {
            var prog = new Progress<string>(s => Post(() => _m.Status = s));
            var found = await LibraryScanner.ScanAsync(roots, prog);
            Post(() => FillList(found, merge));
        }
        finally
        {
            Post(() => _m.IsBusy = false);
        }
    }

    /// <summary>Render scanned (or cached) games into the card list.</summary>
    private void FillList(List<LibraryScanner.ScannedGame> found, bool merge)
    {
                if (!merge)
                    _all.Clear();
                else if (found.Count > 0)
                {
                    var paths = new HashSet<string>(found.Select(g => g.Path), StringComparer.OrdinalIgnoreCase);
                    for (int i = _all.Count - 1; i >= 0; i--)
                        if (paths.Contains(_all[i].Path))
                            _all.RemoveAt(i);
                }
                foreach (var g in found)
                {
                    // Folders stay out (not single files); images ride along
                    // for the console Images catalog, PKGs for Games.
                    if (g.Info.IsFolder)
                        continue;
                    string gid = !string.IsNullOrWhiteSpace(g.Info.TitleId)
                        ? g.Info.TitleId : g.Info.ContentId;
                    string gver = string.IsNullOrWhiteSpace(g.Info.Version)
                        ? "" : " • v" + g.Info.Version.TrimStart('v', 'V');
                    string fmt = string.IsNullOrEmpty(g.Info.Format) ? "pkg" : g.Info.Format;
                    string role = fmt != "pkg" ? "Image"
                        : g.Info.IsDlc ? "DLC"
                        : g.Info.ContentType.Equals("gp", StringComparison.OrdinalIgnoreCase) ? "Patch"
                        : "Game";
                    string meta = gid + gver + (role == "Game" ? "" : " • " + role);
                    _all.Add(new GameItem
                    {
                        Path = g.Path,
                        Title = string.IsNullOrWhiteSpace(g.Info.Title) ? Path.GetFileName(g.Path) : g.Info.Title,
                        Meta = meta,
                        SizeText = Program.FormatSize(g.Info.PackageSize),
                        SizeBytes = g.Info.PackageSize,
                        Platform = g.Info.Format == "pkg"
                            ? (string.IsNullOrWhiteSpace(g.Info.Platform) ? "PKG" : g.Info.Platform)
                            : $"{(string.IsNullOrWhiteSpace(g.Info.Platform) ? "PS5" : g.Info.Platform)} • {g.Info.Format}",
                        Format = fmt,
                        FormatLabel = fmt.ToUpperInvariant(),
                        IsFolder = g.Info.IsFolder,
                        ContentId = g.Info.ContentId,
                        TitleId = g.Info.TitleId ?? "",
                        Version = (g.Info.Version ?? "").TrimStart('v', 'V'),
                        Cover = g.Info.Cover,
                        HasCover = g.Info.Cover != null,
                        IconData = g.Info.IconData,
                        IsPs5 = (g.Info.Platform ?? "").StartsWith("PS5"),
                        IsPs4 = (g.Info.Platform ?? "").StartsWith("PS4"),
                        IsDlc = g.Info.IsDlc,
                        FamilyKey = FamilyKeyOf(g.Info, g.Path),
                        Role = role,
                        CardRadius = new CornerRadius(2),
                        ImageRadius = new CornerRadius((g.Info.Platform ?? "").StartsWith("PS5") ? 13 : 9),
                    });
                }
                LinkFamilies();
                WriteIconDiag();
                BumpLibraryVersion();
                ApplyFilter();
                _m.Status = _all.Count == 0
                    ? (_roots.Count == 0 ? "Add a folder or drives first." : "No PKG files found.")
                    : $"{_all.Count} games in library.";
    }

    /// <summary>
    /// One-click receiver deploy. Uses the console IP when it answers; when the
    /// box is empty or the IP has no loader, sweeps the LAN for a host with
    /// Payload Manager (:8084), elfldr (:9021) or a live receiver (:12800),
    /// switches to that IP, and sends the app's built-in pkg-receiver.elf.
    /// </summary>
    private async Task SendReceiverAsync()
    {
        if (_sendingReceiver)
            return;
        byte[]? elf = ReceiverDeployer.LoadElf();
        if (elf == null)
        {
            _m.Status = "pkg-receiver.elf is missing from this build — reinstall PKG Sender.";
            return;
        }
        _sendingReceiver = true;
        var btn = this.FindControl<Button>("BtnSendElf");
        var dot = this.FindControl<TextBlock>("TestResultText");
        void ShowDot(bool ok)
        {
            _m.TestResult = ok ? "● Connected" : "● Not connected";
            dot.Foreground = new SolidColorBrush(Color.Parse(ok ? "#4FD1A1" : "#F87171"));
            StyleReceiverButton(ok);
        }
        Post(() => { if (btn != null) btn.IsEnabled = false; });
        try
        {
            string ip = (_m.PsIp ?? "").Trim();
            ReceiverDeployResult? res = null;
            string triedIp = "";
            if (ip.Length > 0)
            {
                triedIp = ip;
                Post(() => _m.Status = $"Sending receiver to {ip}…");
                res = await ReceiverDeployer.SendAsync(ip, elf, s => Post(() => _m.Status = s));
                if (res.Ok)
                {
                    Post(() => { _m.Status = res.Message + " Pick games and press Send PKG."; ShowDot(true); });
                    await LiveProbeAsync();
                    return;
                }
            }

            // No IP, a stale IP, or no loader there: find the console ourselves.
            _nets = NetDiscovery.GetLanNetworks();
            if (_nets.Count == 0)
            {
                Post(() => { _m.Status = "No network adapter — check cable/Wi-Fi."; ShowDot(false); });
                return;
            }
            Post(() => _m.Status = triedIp.Length > 0
                ? $"No answer at {triedIp} — looking for the console on the LAN…"
                : "Looking for a console with Payload Manager or elfldr on the LAN…");
            // Do not hide the tried IP from the scan: if it is the only loader
            // host, the real send error from above is the useful message.
            var candidates = await ReceiverDeployer.DiscoverConsolesAsync(_nets, s => Post(() => _m.Status = s));
            if (candidates.Count == 0)
            {
                Post(() =>
                {
                    _m.Status = triedIp.Length > 0
                        ? $"No console found — {triedIp} didn't answer, and the LAN scan found no Payload Manager (:8084), elfldr (:9021) or receiver (:12800)."
                        : "No console found on the LAN — no Payload Manager (:8084), elfldr (:9021) or receiver (:12800) answered.";
                    ShowDot(false);
                });
                return;
            }

            bool sent = false;
            foreach (var cand in candidates)
            {
                string candIp = cand.Ip;
                if (triedIp.Length > 0 && string.Equals(candIp, triedIp, StringComparison.OrdinalIgnoreCase))
                    continue; // already tried at the top with this IP
                Post(() =>
                {
                    ApplyConsole(new ConsoleFound(candIp, null, "loader-sweep"));
                    _m.Status = $"Found console at {candIp} — sending receiver…";
                });
                res = await ReceiverDeployer.SendAsync(candIp, elf, s => Post(() => _m.Status = s));
                if (res.Ok)
                {
                    sent = true;
                    break;
                }
            }
            if (!sent)
            {
                Post(() =>
                {
                    _m.Status = res?.Message ?? "The LAN scan only found the console at the IP that just failed — check Payload Manager / elfldr on the console and retry.";
                    ShowDot(false);
                });
                return;
            }
            ReceiverDeployResult final = res!;
            Post(() => { _m.Status = final.Message + " Pick games and press Send PKG."; ShowDot(true); });
            await LiveProbeAsync();
        }
        catch (Exception ex)
        {
            Post(() => _m.Status = "Send receiver failed: " + ex.Message);
        }
        finally
        {
            _sendingReceiver = false;
            Post(() => { if (btn != null) btn.IsEnabled = true; });
        }
    }

    /// <summary>
    /// Family key: exact TitleId (region codes stay separate families).
    /// Updates share the base TitleId; DLC content ids contain it too.
    /// No TitleId → lone file family (never merged by title text).
    /// </summary>
    private static string FamilyKeyOf(LoopDPI.Core.PkgInfo info, string path)
    {
        string tid = (info.TitleId ?? "").Trim().ToUpperInvariant();
        if (tid.Length >= 4)
            return tid;
        return "FILE:" + Path.GetFileName(path).ToUpperInvariant();
    }

    private static int RoleRank(string role) => role switch
    {
        "Game" => 0,
        "Patch" => 1,
        "DLC" => 2,
        _ => 3, // Image and anything else sorts last, stays visible
    };

    /// <summary>
    /// Second pass over the library: family sizes + tooltip text, so
    /// updates/DLCs are visibly attached to their base game.
    /// </summary>
    private void LinkFamilies()
    {
        var groups = _all.GroupBy(g => g.FamilyKey).ToList();
        foreach (var grp in groups)
        {
            var members = grp.OrderBy(g => RoleRank(g.Role))
                .ThenByDescending(g => g.SizeBytes)
                .ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
            bool linked = !grp.Key.StartsWith("FILE:", StringComparison.Ordinal) && members.Count > 1;
            string tip = linked
                ? "Linked (click 🔗 to show only this family):\n" + string.Join("\n", members.Select(m =>
                    $"• {m.Title} ({m.Role}, {m.SizeText})"))
                : "";
            int upd = members.Count(x => x.Role == "Patch");
            int dlcs = members.Count(x => x.Role == "DLC");
            foreach (var m in members)
            {
                m.FamilyCount = linked ? members.Count : 0;
                m.HasFamily = linked;
                m.FamilyTip = tip;
                m.UpdateCount = linked ? upd : 0;
                m.DlcCount = linked ? dlcs : 0;
            }
        }
    }

    /// <summary>
    /// Icon diagnostic: one line per file (title, role, icon bytes + short
    /// hash) so a wrong cover in family view can be traced to its source.
    /// Written to %AppData%\PkgSender\icon-diag.log on every scan.
    /// </summary>
    private void WriteIconDiag()
    {
        try
        {
            var lines = new List<string> { $"scan {DateTime.Now:yyyy-MM-dd HH:mm:ss} ({_all.Count} files)" };
            foreach (var g in _all.OrderBy(g => g.FamilyKey).ThenBy(g => g.Role))
            {
                int len = g.IconData?.Length ?? 0;
                string hash = "";
                if (len > 0)
                {
                    using var sha = System.Security.Cryptography.SHA1.Create();
                    var h = sha.ComputeHash(g.IconData!);
                    hash = " sha1:" + Convert.ToHexString(h)[..12];
                }
                lines.Add($"{g.FamilyKey} | {g.Role,-5} | icon={len}{hash} | {g.Title} | {g.Path}");
            }
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PkgSender");
            Directory.CreateDirectory(dir);
            File.WriteAllLines(Path.Combine(dir, "icon-diag.log"), lines);
        }
        catch
        {
        }
    }

    /// <summary>Immediate filter entry (platform/sort/toggles/scan).
    /// Typing goes through the debounce timer instead.</summary>
    private void ApplyFilter() => _ = RefreshFilterAsync();

    /// <summary>Skip the debounce (clear buttons, family links).</summary>
    private void ImmediateFilter()
    {
        _searchTimer.Stop();
        _ = RefreshFilterAsync();
    }

    /// <summary>
    /// Filter off the UI thread: snapshot, compute in background, apply on
    /// the UI thread. Stale generations (fast typing) are dropped.
    /// </summary>
    private async Task RefreshFilterAsync()
    {
        int gen = Interlocked.Increment(ref _filterGen);
        GameItem[] snapshot;
        string q = (_m.Search ?? "").Trim().ToLowerInvariant();
        string raw = (_m.Search ?? "").Trim();
        string pf = _m.PlatformFilter ?? "All";
        string sort = _m.SortMode ?? "Name";
        string category = _category;
        string familyKey = _familyFilterKey;
        bool showFolders = category == "DLC" && familyKey.Length == 0;
        try { snapshot = _all.ToArray(); }
        catch { return; }
        // Repeat of the exact same view: skip the background compute.
        string key = $"{_allVersion}|{q}|{pf}|{sort}|{category}|{familyKey}";
        if (_filterCacheValid && key == _filterCacheKey)
        {
            var cached = _filterCache;
            var cachedFolders = _filterCacheFolders;
            Post(() =>
            {
                if (gen != Volatile.Read(ref _filterGen))
                    return;
                ApplyFilteredRows(cached, cachedFolders, q, raw, snapshot.Length, showFolders);
            });
            return;
        }
        var computed = await Task.Run(() =>
        {
            var cf = ComputeFiltered(snapshot, q, pf, sort, category, familyKey);
            var folders = showFolders ? BuildDlcFolders(snapshot, q, pf) : new List<DlcFolderItem>();
            return (cf.Rows, cf.Counts, Folders: folders);
        });
        if (gen != Volatile.Read(ref _filterGen))
            return; // superseded by newer input
        Post(() =>
        {
            if (gen != Volatile.Read(ref _filterGen))
                return;
            _filterCacheKey = key;
            _filterCache = computed.Rows;
            _filterCacheFolders = computed.Folders;
            _filterCacheValid = true;
            _countCache = computed.Counts;
            _countCacheVer = _allVersion;
            ApplyFilteredRows(computed.Rows, computed.Folders, q, raw, snapshot.Length, showFolders);
        });
    }

    /// <summary>Push computed rows into the visible list + labels (UI thread).</summary>
    private void ApplyFilteredRows(List<GameItem> rows, List<DlcFolderItem> folders, string q, string raw, int total, bool showFolders)
    {
        _m.ShowDlcFolders = showFolders;
        _m.DlcFolders.Clear();
        if (showFolders)
            foreach (var f in folders)
                _m.DlcFolders.Add(f);
        _m.Games.Clear();
        if (!showFolders)
            foreach (var g in rows)
                _m.Games.Add(g);
        int shown = showFolders ? folders.Count : _m.Games.Count;
        bool filtering = q.Length > 0;
        _m.IsFiltering = filtering;
        _m.FilterLabel = filtering
            ? (shown == 0
                ? $"🔍 No matches for \"{raw}\""
                : $"🔍 Filtered by \"{raw}\" — {shown} of {total} shown")
            : "";
        UpdateGamesLabel();
    }

    // Filter cache: Show-all (and any repeated view) skips recompute.
    // Bumped whenever the library contents change (scan).
    private int _allVersion;
    private string _filterCacheKey = "";
    private List<GameItem> _filterCache = new();
    private List<DlcFolderItem> _filterCacheFolders = new();
    private bool _filterCacheValid;
    private sealed record LibraryCounts(int Ps5, int Ps4, int Fams, int Games, int Updates, int Dlcs, int Images);
    private LibraryCounts _countCache = new(0, 0, 0, 0, 0, 0, 0);
    private int _countCacheVer = -1;

    /// <summary>Call after _all changes (UI thread): drops cached views.</summary>
    private void BumpLibraryVersion()
    {
        _allVersion++;
        _filterCacheValid = false;
    }

    /// <summary>Pure filter+sort over a snapshot (background-thread safe).</summary>
    private static bool PlatformOk(GameItem g, string pf) =>
        pf == "PS5" ? g.Platform.StartsWith("PS5") :
        pf == "PS4" ? g.Platform.StartsWith("PS4") : true;

    private static (List<GameItem> Rows, LibraryCounts Counts) ComputeFiltered(
        GameItem[] all, string q, string pf, string sort, string category, string familyKey)
    {
        int ps5 = 0, ps4 = 0, games = 0, updates = 0, dlcs = 0, images = 0;
        var famSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in all)
        {
            if (a.Platform.StartsWith("PS5")) ps5++;
            else if (a.Platform.StartsWith("PS4")) ps4++;
            famSet.Add(a.FamilyKey);
            if (!PlatformOk(a, pf)) continue;
            switch (a.Role)
            {
                case "Game": games++; break;
                case "Patch": updates++; break;
                case "DLC": dlcs++; break;
                case "Image": images++; break;
            }
        }
        var list = new List<GameItem>(all.Length);
        foreach (var g in all)
        {
            if (!PlatformOk(g, pf)) continue;
            bool catOk = category switch
            {
                "Games" => g.Role == "Game",
                "Updates" => g.Role == "Patch",
                "DLC" => g.Role == "DLC",
                "Images" => g.Role == "Image",
                _ => true,
            };
            if (!catOk) continue;
            if (familyKey.Length > 0 && !string.Equals(g.FamilyKey, familyKey, StringComparison.OrdinalIgnoreCase))
                continue;
            if (q.Length == 0 || g.SearchHay.Contains(q, StringComparison.Ordinal))
                list.Add(g);
        }
        IEnumerable<GameItem> MemberOrder(IEnumerable<GameItem> ms) => ms
            .OrderBy(g => RoleRank(g.Role))
            .ThenByDescending(g => g.SizeBytes)
            .ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase);
        // Families stay contiguous in every mode; the family is positioned
        // by its base item (first Game-rank member, else biggest member).
        GameItem Rep(IGrouping<string, GameItem> grp)
        {
            var ordered = MemberOrder(grp).ToList();
            return ordered.FirstOrDefault(g => g.Role == "Game") ?? ordered[0];
        }
        var families = list.GroupBy(g => g.FamilyKey).ToList();
        IEnumerable<IGrouping<string, GameItem>> orderedFams = sort switch
        {
            "Size ↓" => families.OrderByDescending(f => Rep(f).SizeBytes).ThenBy(f => Rep(f).Title, StringComparer.OrdinalIgnoreCase),
            "Size ↑" => families.OrderBy(f => Rep(f).SizeBytes).ThenBy(f => Rep(f).Title, StringComparer.OrdinalIgnoreCase),
            _ => families.OrderBy(f => Rep(f).Title, StringComparer.OrdinalIgnoreCase),
        };
        var ordered = new List<GameItem>(list.Count);
        foreach (var fam in orderedFams)
            foreach (var g in MemberOrder(fam))
                ordered.Add(g);
        return (ordered, new LibraryCounts(ps5, ps4, famSet.Count, games, updates, dlcs, images));
    }

    /// <summary>DLC section: one folder row per game family that has DLC files.</summary>
    private static List<DlcFolderItem> BuildDlcFolders(GameItem[] all, string q, string pf)
    {
        var folders = new List<DlcFolderItem>();
        foreach (var grp in all.GroupBy(g => g.FamilyKey))
        {
            if (string.IsNullOrEmpty(grp.Key)) continue;
            var members = grp.ToList();
            var dlcs = members.Where(g => g.Role == "DLC" && PlatformOk(g, pf))
                .OrderByDescending(g => g.SizeBytes).ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase).ToList();
            if (dlcs.Count == 0) continue;
            var bases = members.Where(g => g.Role == "Game" && PlatformOk(g, pf))
                .OrderByDescending(g => g.SizeBytes).ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase).ToList();
            var rep = bases.FirstOrDefault() ?? dlcs[0];
            if (q.Length > 0 &&
                !(rep.SearchHay.Contains(q, StringComparison.Ordinal)) &&
                !dlcs.Any(d => d.SearchHay.Contains(q, StringComparison.Ordinal)))
                continue;
            long total = dlcs.Sum(d => d.SizeBytes);
            int updCount = members.Count(g => g.Role == "Patch" && PlatformOk(g, pf));
            string meta = $"{dlcs.Count} DLC • {Program.FormatSize(total)}" +
                          (updCount > 0 ? $" • {updCount} update{(updCount == 1 ? "" : "s")}" : "");
            folders.Add(new DlcFolderItem
            {
                FamilyKey = grp.Key,
                Title = bases.Count > 0 ? bases[0].Title : $"DLC — {dlcs[0].Title}",
                Meta = meta,
                CountLabel = $"DLC {dlcs.Count}",
                Cover = bases.FirstOrDefault()?.Cover ?? dlcs.FirstOrDefault(d => d.HasCover)?.Cover,
                DlcCount = dlcs.Count,
                UpdateCount = updCount,
            });
        }
        return folders.OrderBy(f => f.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void UpdateGamesLabel()
    {
        if (_all.Count == 0)
        {
            // Empty library: spell out the next steps instead of "0 games in 0 families".
            _m.GamesLabel = "No games yet — press Scan drives… (or + Add folder), pick games, then Send PKG.";
            return;
        }
        // Counts come from the last background compute (cached) — no more
        // full passes over a huge _all on the UI thread per keystroke.
        var c = _countCache;
        string scope;
        int selCount = 0;
        if (_m.ShowDlcFolders)
        {
            int n = _m.DlcFolders.Count;
            int d = c.Dlcs;
            scope = $"{n} {(n == 1 ? "game" : "games")} with DLC — {d} DLC file{(d == 1 ? "" : "s")}" +
                    (_m.PlatformFilter is "PS5" or "PS4" ? $" • {_m.PlatformFilter}" : "");
        }
        else
        {
            var sel = this.FindControl<ListBox>("GamesList").SelectedItems;
            selCount = sel?.Count ?? 0;
            (string one, string many) = _category switch
            {
                "Games" => ("game", "games"),
                "Updates" => ("update", "updates"),
                "DLC" => ("DLC", "DLC"),
                "Images" => ("image", "images"),
                _ => ("item", "items"),
            };
            int n = _m.Games.Count;
            string countLabel = $"{n} {(n == 1 ? one : many)}";
            if (_familyFilterKey.Length > 0)
            {
                string title = string.IsNullOrWhiteSpace(_familyFilterTitle) ? _familyFilterKey : _familyFilterTitle;
                scope = $"{title} — {countLabel}";
            }
            else if (_category == "All")
            {
                scope = $"{countLabel} in {c.Fams} families ({c.Ps5} PS5 • {c.Ps4} PS4)";
            }
            else
            {
                scope = countLabel + (_m.PlatformFilter is "PS5" or "PS4" ? $" • {_m.PlatformFilter}" : "");
            }
        }
        _m.GamesLabel = selCount > 0 ? $"{scope} • {selCount} selected" : scope;
    }

    private ListBox GamesBox => this.FindControl<ListBox>("GamesList");

    private void UpdateQueueLabel()
    {
        int done = _m.Queue.Count(q => q.State == "sent");
        int failed = _m.Queue.Count(q => q.State == "failed");
        _m.QueueLabel = _m.Queue.Count == 0 ? "Queue is empty" : $"{done}/{_m.Queue.Count} sent" + (failed > 0 ? $", {failed} failed" : "");
        RefreshReorderFlags();
        // Global switch follows the rows: anything running -> offer Pause
        // all, everything parked -> offer Resume all. Control touch via Post
        // (this also runs on worker threads).
        bool anyRunning = _m.Queue.Any(q => !q.IsSent && !q.IsPaused &&
            q.State is "queued" or "sending" or "copying");
        string label = anyRunning ? "⏸ Pause all" : "▶ Resume all";
        Post(() =>
        {
            var b = this.FindControl<Button>("BtnPauseAll");
            if (b != null)
                b.Content = label;
        });
    }

    private static bool IsPkg(GameItem g) => g.Format == "pkg" && !g.IsFolder;

    private sealed record QueueItemOutcome(GameItem Game, bool Queued, bool Resumed, string? Error, QueueItem? Row);

    private sealed class QueueOutcome
    {
        public List<QueueItemOutcome> Items { get; } = new();
        public bool AlreadyRunning { get; set; }
        public string? ServerError { get; set; }
    }

    /// <summary>
    /// Queue the selection for install. Never blocks a running queue:
    /// new items just append and the console takes them in order.
    /// </summary>
    private void EnqueuePkgs()
    {
        var picked =
            GamesBox.SelectedItems?.Cast<GameItem>().ToList() ?? new();
        if (picked.Count == 0)
        {
            _m.Status = "Select games first (Ctrl+click / Shift+click).";
            return;
        }
        EnqueueGames(picked);
    }

    /// <summary>
    /// Shared queue path for Send PKG, double-click, drag&amp;drop and
    /// external handoff: same dedupe, resume and server rules, no duplicated logic.
    /// </summary>
    private void EnqueueGames(IEnumerable<GameItem> picked)
    {
        var wanted = picked.Where(IsPkg).ToList();
        if (wanted.Count == 0)
        {
            _m.Status = "No .pkg in the selection — pick PKG files to install.";
            return;
        }
        var outcome = QueueGamesCore(wanted);
        if (outcome.ServerError != null)
        {
            _m.Status = outcome.ServerError;
            return;
        }
        int added = outcome.Items.Count(i => i.Queued && !i.Resumed);
        int resumed = outcome.Items.Count(i => i.Queued && i.Resumed);
        if (added == 0 && resumed == 0)
        {
            _m.Status = "Already in queue — use Resume on its row for stopped items.";
            return;
        }
        if (added == 0)
        {
            _m.Status = "Resuming…";
            return;
        }
        if (outcome.AlreadyRunning)
            _m.Status = $"Queued {added} more — console takes them in order.";
    }

    /// <summary>
    /// Core queue step (UI thread only): dedupe against queued/active rows,
    /// resume stopped rows, start the file server and append "queued" rows.
    /// Starts the queue worker when idle (normal Send PKG behaviour). One
    /// outcome per input item, in input order, so callers can report exactly
    /// what was queued.
    /// </summary>
    private QueueOutcome QueueGamesCore(IReadOnlyList<GameItem> wanted)
    {
        var outcome = new QueueOutcome();
        // Don't double-push a file that's already queued/downloading; use its
        // Resume button instead (same URL -> console continues, not restarts).
        // Queue rows in "queued"/"sending" state also count: a row popped by
        // the worker for pushing is briefly neither in _runQueue nor active.
        HashSet<string> busy;
        var resumable = new Dictionary<string, QueueItem>(StringComparer.OrdinalIgnoreCase);
        lock (_runLock)
        {
            busy = new HashSet<string>(
                _runQueue.Select(q => q.Game.Path)
                    .Concat(_activeIds.Keys.Select(q => q.Game.Path))
                    .Concat(_m.Queue.Where(q => !q.IsSent && !q.CanResume && q.State is "queued" or "sending")
                        .Select(q => q.Game.Path)),
                StringComparer.OrdinalIgnoreCase);
            // Re-installing a stopped row = resume it (same URL, no duplicate row).
            foreach (var q in _m.Queue)
            {
                if (q.CanResume && q.Game != null && !resumable.ContainsKey(q.Game.Path))
                    resumable[q.Game.Path] = q;
            }
        }
        var toAdd = new List<(int Index, GameItem Game)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < wanted.Count; i++)
        {
            var g = wanted[i];
            if (!seen.Add(g.Path) || busy.Contains(g.Path))
            {
                outcome.Items.Add(new QueueItemOutcome(g, false, false, "already in queue", null));
                continue;
            }
            if (resumable.TryGetValue(g.Path, out var row))
            {
                ResumeRow(row);
                outcome.Items.Add(new QueueItemOutcome(g, true, true, null, row));
            }
            else
            {
                toAdd.Add((outcome.Items.Count, g));
                outcome.Items.Add(new QueueItemOutcome(g, false, false, null, null));
            }
        }
        if (toAdd.Count == 0)
            return outcome;
        var keep = AppSettings.Load();
        keep.PsIp = _m.PsIp;
        keep.PcIp = _m.PcIp;
        keep.Save();

        try
        {
            EnsureServer();
        }
        catch (Exception ex)
        {
            outcome.ServerError = "File server failed (port 9898 busy — another sender running?): " + Short(ex.Message);
            foreach (var (index, _) in toAdd)
                outcome.Items[index] = outcome.Items[index] with { Error = outcome.ServerError };
            return outcome;
        }

        lock (_runLock)
        {
            foreach (var (index, g) in toAdd)
            {
                var qi = new QueueItem { Game = g, State = "queued", Message = "waiting…" };
                _m.Queue.Add(qi);
                _runQueue.Add(qi);
                outcome.Items[index] = outcome.Items[index] with { Queued = true, Row = qi };
            }
            outcome.AlreadyRunning = _running;
            if (!_running)
                _running = true;
        }
        UpdateQueueLabel();
        if (!outcome.AlreadyRunning)
            _ = RunQueueAsync();
        return outcome;
    }

    // ── Cross-app handoff (PKG Viewer -> Send queue) ─────────────────────
    // Wire rules + path validation live in LoopDPI.Core.LocalHandoff. Live
    // requests arrive on the listener's socket thread; file-inbox messages
    // arrive on the UI timer. Both funnel into EnqueueHandoffAsync, which
    // parses on a worker thread and queues on the Avalonia UI thread.

    private sealed record PreparedHandoffItem(string RequestedPath, string FullPath, GameItem? Game, string? Error);

    /// <summary>
    /// Queue files handed over by another local app (live IPC, inbox file or
    /// --enqueue). Validates and reads metadata on a worker thread with the
    /// same reader as the library scanner/drag&amp;drop, then adds normal
    /// "queued" rows on the UI thread (no direct push; normal queue rules).
    /// Safe to call from any thread. The reply reflects what was queued.
    /// </summary>
    public async Task<HandoffIpcReply> EnqueueHandoffAsync(IReadOnlyList<string> requestedPaths, string source)
    {
        var prepared = await Task.Run(() => PrepareHandoffItems(requestedPaths));
        return await Dispatcher.UIThread.InvokeAsync(() => QueueHandoffOnUi(prepared, source));
    }

    private List<PreparedHandoffItem> PrepareHandoffItems(IReadOnlyList<string> requestedPaths)
    {
        var list = new List<PreparedHandoffItem>();
        foreach (var raw in requestedPaths)
        {
            string requested = raw ?? "";
            if (!LocalHandoff.ValidateEnqueuePath(requested, out string full, out string error))
            {
                list.Add(new PreparedHandoffItem(requested, requested, null, error));
                continue;
            }
            LoopDPI.Core.PkgInfo? info = null;
            try
            {
                info = LoopDPI.Core.GameReader.Read(full);
            }
            catch
            {
            }
            if (info == null || info.IsFolder || !string.Equals(info.Format, "pkg", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new PreparedHandoffItem(requested, full, null, "not a readable .pkg file"));
                continue;
            }
            list.Add(new PreparedHandoffItem(requested, full, ToGameItem(full, info), null));
        }
        return list;
    }

    /// <summary>UI-thread half of EnqueueHandoffAsync: queue + present + status.</summary>
    private HandoffIpcReply QueueHandoffOnUi(List<PreparedHandoffItem> prepared, string source)
    {
        var results = new HandoffItemResult?[prepared.Count];
        var games = new List<(int Index, GameItem Game)>();
        for (int i = 0; i < prepared.Count; i++)
        {
            var p = prepared[i];
            if (p.Game == null)
                results[i] = new HandoffItemResult { Path = p.RequestedPath, Ok = false, Error = p.Error ?? "invalid path" };
            else
                games.Add((i, p.Game));
        }
        var queuedNames = new List<string>();
        var touchedRows = new List<QueueItem>();
        if (games.Count > 0)
        {
            var outcome = QueueGamesCore(games.Select(g => g.Game).ToList());
            for (int k = 0; k < games.Count; k++)
            {
                var o = outcome.Items[k];
                int idx = games[k].Index;
                results[idx] = new HandoffItemResult
                {
                    Path = prepared[idx].RequestedPath,
                    Ok = o.Queued,
                    Error = o.Queued ? null : (o.Error ?? "not queued"),
                };
                if (o.Queued)
                {
                    queuedNames.Add(Path.GetFileName(prepared[idx].FullPath));
                    if (o.Row != null)
                        touchedRows.Add(o.Row);
                }
            }
        }
        var items = results.Select(r => r!).ToList();
        var reply = LocalHandoff.EnqueueReply(items);
        int queued = reply.Queued ?? 0;
        int skipped = reply.Skipped ?? 0;
        if (queued > 0)
        {
            string from = string.IsNullOrWhiteSpace(source) ? "handoff" : source.Trim();
            string names = queuedNames.Count == 1
                ? queuedNames[0]
                : queuedNames[0] + ", " + queuedNames[1] + (queuedNames.Count > 2 ? $" +{queuedNames.Count - 2} more" : "");
            _m.Status = queuedNames.Count == 1
                ? $"Queued from {from}: {names}" + (skipped > 0 ? $" ({skipped} skipped)" : "")
                : $"Queued {queued} files from {from}: {names}" + (skipped > 0 ? $" ({skipped} skipped)" : "");
            PresentHandoff(touchedRows);
        }
        else if (skipped > 0)
        {
            _m.Status = "Handoff skipped: " + (items.FirstOrDefault(i => !i.Ok)?.Error ?? "nothing queued") + ".";
        }
        return reply;
    }

    /// <summary>
    /// Bring the main window forward with the Send queue visible after an
    /// external handoff queued something. Rows stay "queued" like Send PKG;
    /// nothing is sent outside the normal queue rules.
    /// </summary>
    private void PresentHandoff(IReadOnlyList<QueueItem> rows)
    {
        var queue = this.FindControl<Border>("QueuePanel");
        if (queue != null)
            queue.IsVisible = true;
        var queueList = this.FindControl<ListBox>("QueueList");
        if (queueList != null && rows.Count > 0)
        {
            try
            {
                queueList.ScrollIntoView(rows[0]);
            }
            catch
            {
            }
        }
        if (Top is not Window w)
            return;
        if (w.WindowState == WindowState.Minimized)
            w.WindowState = WindowState.Normal;
        if (!w.IsVisible)
            w.Show();
        w.Activate();
        // Windows only lets the foreground app take focus; a brief topmost
        // flip is the reliable nudge when another app (PKG Viewer) called us.
        w.Topmost = true;
        w.Topmost = false;
    }

    /// <summary>Live IPC handler: runs on a socket thread, marshals to the UI thread inside EnqueueHandoffAsync.</summary>
    private Task<HandoffIpcReply> HandleHandoffEnqueueAsync(HandoffIpcRequest req)
    {
        string source = string.IsNullOrWhiteSpace(req.Source) ? "PKG Viewer" : req.Source!.Trim();
        var paths = req.Paths ?? new List<string>();
        return EnqueueHandoffAsync(paths, source);
    }

    /// <summary>--enqueue paths that found no running instance when the exe started.</summary>
    private async Task ApplyPendingCliEnqueueAsync()
    {
        string[] pending = Program.TakePendingEnqueue();
        if (pending.Length == 0)
            return;
        try
        {
            await EnqueueHandoffAsync(pending, "command line");
        }
        catch
        {
        }
    }

    /// <summary>
    /// File-inbox fallback: each top-level *.json in
    /// %LOCALAPPDATA%\Loopayeh\Handoff\pkg-sender\inbox\ is one
    /// {"v":1,"action":"enqueue","source":...,"path":...,"created":...}
    /// message. Claims (renames to *.tmp) before reading so another running
    /// instance cannot take the same message; valid messages are queued then
    /// deleted, invalid/unsupported/unreadable ones go to inbox\rejected\.
    /// </summary>
    private async Task DrainHandoffInboxAsync()
    {
        if (_handoffDraining)
            return;
        _handoffDraining = true;
        try
        {
            foreach (var file in LocalHandoff.ListInboxFiles())
            {
                string originalName = Path.GetFileName(file);
                if (!LocalHandoff.TryClaimInboxFile(file, out string claimed))
                    continue;
                string? text = null;
                try
                {
                    text = File.ReadAllText(claimed);
                }
                catch
                {
                }
                if (text == null || !LocalHandoff.TryParseInboxMessage(text, out var msg, out _))
                {
                    LocalHandoff.RejectInboxFile(claimed, originalName);
                    continue;
                }
                string source = string.IsNullOrWhiteSpace(msg!.Source) ? "PKG Viewer" : msg.Source!.Trim();
                bool processed = false;
                try
                {
                    await EnqueueHandoffAsync(new[] { msg.Path! }, source);
                    processed = true;
                }
                catch
                {
                }
                if (processed)
                {
                    try
                    {
                        File.Delete(claimed);
                    }
                    catch
                    {
                    }
                }
                else
                {
                    LocalHandoff.RejectInboxFile(claimed, originalName);
                }
            }
        }
        finally
        {
            _handoffDraining = false;
        }
    }

    /// <summary>
    /// Copy selected image files (.exfat/.ffpkg/.ffpfsc) to /data/homebrew:
    /// the receiver pulls each file from our file server itself (same
    /// mechanism as its console Images tab). Covers show on cards whenever
    /// the image parse yields an icon.
    /// </summary>
    private async Task CopyImagesAsync(IEnumerable<GameItem>? only = null)
    {
        try
        {
            await CopyImagesInnerAsync(only);
        }
        catch (Exception ex)
        {
            _m.Status = "Copy crashed: " + Short(ex.Message);
        }
    }

    private async Task CopyImagesInnerAsync(IEnumerable<GameItem>? only = null)
    {
        var picked = (only ?? GamesBox.SelectedItems?.Cast<GameItem>() ?? Enumerable.Empty<GameItem>())
            .Where(g => g.Role == "Image" && !g.IsFolder)
            .ToList();
        if (picked.Count == 0)
        {
            _m.Status = "No images in the selection — pick .exfat/.ffpkg/.ffpfsc rows (IMG badge).";
            return;
        }
        if (string.IsNullOrWhiteSpace(_m.PsIp))
        {
            _m.Status = "No console address — set it at the top (Test to verify).";
            return;
        }
        if (string.IsNullOrWhiteSpace(_m.PcIp))
        {
            _m.Status = "No PC address selected — pick it at the top first.";
            return;
        }
        try
        {
            EnsureServer();
        }
        catch (Exception ex)
        {
            _m.Status = "File server failed (port 9898 busy — another sender running?): " + Short(ex.Message);
            return;
        }
        int ok = 0;
        _copyStop = false;
        foreach (var g in picked)
        {
            string id = IdFor(g);
            _registry[id] = g.Path;
            string url = _server!.UrlFor(_m.PcIp, id);
            string remote = "/data/homebrew/" + Path.GetFileName(g.Path);
            // File on the console? Always offer Overwrite; Resume only if partial.
            bool resume = false;
            {
                var (exists, size) = await LoopDPI.Core.ConsoleClient.StatAsync(_m.PsIp, remote);
                if (exists && size >= 0)
                {
                    bool partial = size > 0 && size < g.SizeBytes;
                    bool complete = g.SizeBytes > 0 && size == g.SizeBytes;
                    var owner = Top as Window;
                    var dlg = new CopyChoiceDialog(Path.GetFileName(g.Path),
                        Program.FormatSize(size), Program.FormatSize(g.SizeBytes), partial);
                    if (complete)
                        _m.Status = $"{g.Title} is already there — overwrite?";
                    await dlg.ShowDialog(owner);
                    if (dlg.Result == CopyChoiceDialog.Choice.Cancel)
                    {
                        _m.Status = $"Skipped {g.Title}.";
                        continue;
                    }
                    if (complete && dlg.Result == CopyChoiceDialog.Choice.Resume)
                    {
                        var doneRow = new QueueItem { Game = g, State = "sent", Message = "already there ✓", Percent = 100, IsSent = true };
                        _m.Queue.Add(doneRow);
                        UpdateQueueLabel();
                        ok++;
                        continue;
                    }
                    resume = dlg.Result == CopyChoiceDialog.Choice.Resume;
                }
            }
            _m.Status = $"Copying {g.Title} to homebrew…";
            // Local preflight: can our own server serve this id at all?
            string localCheck;
            try
            {
                using var hc = new System.Net.Http.HttpClient(
                    new System.Net.Http.HttpClientHandler { UseProxy = false })
                    { Timeout = TimeSpan.FromSeconds(10) };
                using var hr = await hc.SendAsync(new System.Net.Http.HttpRequestMessage(
                    System.Net.Http.HttpMethod.Head, url));
                localCheck = ((int)hr.StatusCode).ToString();
            }
            catch (Exception ex)
            {
                localCheck = "LOCAL-FAIL:" + Short(ex.Message);
            }
            var (started, reply) = await LoopDPI.Core.ConsoleClient.PullAsync(_m.PsIp, url, remote, resume);
            PullLog($"{DateTime.Now:HH:mm:ss} {g.Title} local={localCheck} started={started} reply={reply}");
            if (started)
            {
                ok++;
                // Copy rows live in the queue below with their own progress
                // bar (State "copying": per-row ⏸ pauses the receiver pull).
                var row = new QueueItem { Game = g, State = "copying", Message = resume ? "resuming…" : "copying…", Percent = 0 };
                _m.Queue.Add(row);
                UpdateQueueLabel();
                // Follow the copy: poll the receiver's pull progress so a
                // 36GB image doesn't look dead while it downloads.
                long lastGot = 0;
                DateTime lastT = DateTime.UtcNow;
                for (int t = 0; t < 7200; t++)
                {
                    await Task.Delay(3000);
                    if (!_m.Queue.Contains(row))
                        break; // user removed the row
                    var (active, name, got, want, isPaused) = await LoopDPI.Core.ConsoleClient.GetPullAsync(_m.PsIp);
                    if (!active)
                    {
                        if (_copyStop)
                        {
                            row.State = "failed";
                            row.Message = "stopped — partial kept, Copy again to resume";
                            break;
                        }
                        // Worker is done (or died fast) — verify by size,
                        // never trust silence: compare remote vs local bytes.
                        var (exists, size) = await LoopDPI.Core.ConsoleClient.StatAsync(_m.PsIp, remote);
                        if (exists && size == g.SizeBytes && g.SizeBytes > 0)
                        {
                            Post(() => MarkSent(row, Program.FormatSize(size) + " verified ✓"));
                        }
                        else
                        {
                            row.State = "failed";
                            row.Message = exists
                                ? $"size mismatch (console {Program.FormatSize(size)}) — retry"
                                : "not on console — check console notification, retry";
                        }
                        break;
                    }
                    DateTime now = DateTime.UtcNow;
                    double dt = (now - lastT).TotalSeconds;
                    double bps = dt > 0.5 && got >= lastGot ? (got - lastGot) / dt : -1;
                    lastGot = got;
                    lastT = now;
                    row.Percent = want > 0 ? Math.Min(100, got * 100.0 / want) : 0;
                    row.Message = isPaused ? "paused" : want > 0
                        ? $"{Program.FormatSize(got)} / {Program.FormatSize(want)}"
                        : $"{Program.FormatSize(got)}";
                    // Live speed lives in the bottom bar (same as PKG installs).
                    if (isPaused)
                        Post(() => { _m.SpeedText = "paused"; _m.EtaText = ""; });
                    else if (bps >= 0)
                    {
                        string eta = bps > 0 && want > got ? FormatEta((want - got) / bps) : "";
                        string spd = FormatSpeed(bps);
                        Post(() => { _m.SpeedText = spd; _m.EtaText = eta; });
                    }
                }
                if (row.State == "copying" && _m.Queue.Contains(row))
                {
                    row.State = "failed";
                    row.Message = "stalled — retry Copy images";
                }
                ClearCopySpeed();
                UpdateQueueLabel();
            }
            else
                _m.Status = $"Copy failed for {g.Title}: local={localCheck} console={CopyHint(reply)}";
        }
        if (ok > 0)
            _m.Status = picked.Count == ok
                ? $"Copy started for {ok} image(s) — watch the console notifications."
                : $"Copy started for {ok}/{picked.Count} image(s), {picked.Count - ok} failed.";
    }

    /// <summary>
    /// Append pull diagnostics (PC-side + console reply) for copy debugging.
    /// </summary>
    private static void PullLog(string line)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PkgSender");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "pull-debug.log"), line + Environment.NewLine);
        }
        catch
        {
        }
    }

    private void EnsureServer()
    {
        if (_server != null)
            return;
        _server = new RangeFileServer(_registry);
        _server.CopyBufferSize = 1024 * 1024; // desktop: 1MB pump buffer (phones stay 256KB)
        _server.FileRequested += id =>
        {
            _lastServe = DateTime.UtcNow;
            Post(() => OnConsolePkgRequest(id));
            Post(UpdateShareLabel);
            try
            {
                File.AppendAllText(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "PkgSender", "push-debug.log"),
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [http] console requested /pkg/{id}\n");
            }
            catch { }
        };
        _server.RequestLog = line =>
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "PkgSender", "push-debug.log"),
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [http] {line}\n");
            }
            catch { }
        };
        _server.Start();
    }

    private bool _shared;
    private DateTime _lastServe = DateTime.MinValue;

    // Console-web installs/downloads: the catalog page on the PS5 pulls
    // /pkg/{id} directly from this PC (no Send PKG push). Track each active
    // id with an auto-created queue row so progress, speed and ETA show up
    // in the Send queue and the bottom status bar, exactly like Send PKG.
    private readonly Dictionary<string, QueueItem> _consoleRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<QueueItem, string> _consoleRowIds = new();
    private readonly Dictionary<QueueItem, (DateTime T, long Bytes)> _consoleSpeed = new();
    private readonly Dictionary<QueueItem, int> _consoleIdle = new();
    private readonly Dictionary<string, DateTime> _consoleLastReq = new(StringComparer.OrdinalIgnoreCase);
    private readonly Avalonia.Threading.DispatcherTimer _consoleTimer = new();

    /// <summary>
    /// Share button states: idle ghost ("Share to console"), sending
    /// ("Sharing…", disabled while the server + announce start), live
    /// ("Shared ✓ — tap to stop", blue), and console activity
    /// ("Serving to console…", 10s after the last request).
    /// </summary>
    private void UpdateShareLabel()
    {
        var btn = this.FindControl<Button>("BtnShare");
        if (btn == null)
            return;
        if (!_shared)
        {
            btn.IsEnabled = true;
            btn.Classes.Set("ghost", true);
            btn.Content = "Share to console";
            return;
        }
        bool serving = (DateTime.UtcNow - _lastServe).TotalSeconds < 10;
        btn.IsEnabled = true;
        btn.Classes.Set("ghost", false);
        btn.Content = serving ? "Serving to console…" : "Shared ✓ — tap to stop";
    }

    /// <summary>
    /// Share toggle (console browser catalog): the receiver pulls
    /// GET /catalog + /icon/{id} from this PC and installs via its own page.
    /// </summary>
    private void ToggleShare() => SetPublish(!_shared);

    private void SetPublish(bool on)
    {
        if (on)
        {
            var btn = this.FindControl<Button>("BtnShare");
            if (btn != null)
            {
                btn.IsEnabled = false;
                btn.Classes.Set("ghost", true);
                btn.Content = "Sharing…";
            }
            try
            {
                EnsureServer();
            }
            catch (Exception ex)
            {
                Post(() =>
                {
                    _shared = false;
                    UpdateShareLabel();
                    _m.Status = "File server failed (port 9898 busy — another sender running?): " + ex.Message;
                });
                return;
            }
            _server!.CatalogProvider = BuildCatalog;
            StartPcAnnounce();
            _shared = true;
            Post(() =>
            {
                UpdateShareLabel();
                _m.Status = $"Library shared: {_server!.CatalogUrlFor(_m.PcIp)} — open it from the console browser (pkg remote installer).";
            });
        }
        else
        {
            if (_server != null)
                _server.CatalogProvider = null;
            StopPcAnnounce();
            _shared = false;
            Post(() =>
            {
                UpdateShareLabel();
                _m.Status = "Library unshared.";
            });
        }
    }

    private System.Threading.CancellationTokenSource? _publishCts;

    /// <summary>Broadcast our catalog endpoint while published (console auto-find).</summary>
    private void StartPcAnnounce()
    {
        StopPcAnnounce();
        var cts = new System.Threading.CancellationTokenSource();
        _publishCts = cts;
        _ = LoopDPI.Core.NetDiscovery.AnnouncePcAsync(_m.PcIp, _server!.Port, cts.Token);
    }

    private void StopPcAnnounce()
    {
        try { _publishCts?.Cancel(); } catch { }
        _publishCts = null;
    }

    /// <summary>
    /// Snapshot the scanned PKG list into catalog rows. Runs on the file
    /// server thread — defensive copy, never throws.
    /// </summary>
    private IReadOnlyList<LoopDPI.Core.CatalogEntry> BuildCatalog()
    {
        var rows = new List<LoopDPI.Core.CatalogEntry>();
        try
        {
            GameItem[] snap;
            lock (_runLock)
            {
                snap = _all.ToArray();
            }
            foreach (var g in snap)
            {
                if (g.IsFolder)
                    continue;
                string id = IdFor(g);
                _registry[id] = g.Path;
                // A fresh catalog fetch (console Refresh) means fresh intent
                // to serve: heal ids stuck revoked by an old cancel/pause,
                // which otherwise 404 both /pkg and /icon forever on web installs.
                _server?.Unrevoke(id);
                bool hasIcon = false;
                // Patches/DLCs often bundle no icon: fall back to the base
                // game's cover so every web card has one.
                if (EffectiveIcon(g) is { Length: > 0 } icon)
                {
                    _server?.RegisterIcon(id, icon);
                    hasIcon = true;
                }
                rows.Add(new LoopDPI.Core.CatalogEntry
                {
                    Id = id,
                    Title = g.Title,
                    TitleId = g.TitleId,
                    Version = g.Version,
                    Size = g.SizeBytes,
                    SizeText = g.SizeText,
                    Role = g.Role,
                    FamilyKey = g.FamilyKey,
                    Platform = g.IsPs4 ? "PS4" : "PS5",
                    Format = g.Format,
                    File = System.IO.Path.GetFileName(g.Path),
                    HasIcon = hasIcon,
                });
            }
        }
        catch
        {
        }
        return rows;
    }

    // Pushed items awaiting their download, with server url-id, idle ticks
    // and push time. Guarded by _runLock. (Like DPI: push everything fast,
    // the console queues installs itself and pulls one file at a time.)
    private readonly Dictionary<QueueItem, string> _activeIds = new();
    private readonly Dictionary<QueueItem, int> _activeIdle = new();
    private readonly Dictionary<QueueItem, DateTime> _activeSince = new();
    // Last (time, bytes) per active row: 10 min of zero progress mid-download
    // fails the row honestly (manual ⟳ Reinstall) — never auto-retried,
    // never blocking the rest of the queue.
    private readonly Dictionary<QueueItem, (DateTime T, long Bytes)> _stallSince = new();
    // ETA tracking: last (time, total served bytes) sample across ticks.
    private DateTime _etaLastTime = DateTime.UtcNow;
    private long _etaLastServed;

    // DPI model: push, the console owns its install queue (BGFT/RPI keep
    // going even if this app closes). The worker tracks progress — it never
    // auto-retries. A stuck row fails honestly (manual ⟳ Reinstall).
    // Sequential (PS4) gate: the next push waits until the previous download
    // is done — unless it stalls (no bytes for GateSkipAfter), in which case
    // the next one goes anyway while the stalled row keeps its own honest
    // timeout. So pause-on-console holds the gate briefly, never forever.
    private static readonly TimeSpan GateSkipAfter = TimeSpan.FromSeconds(60);

    private async Task RunQueueAsync()
    {
        Post(() => _m.IsSending = true);
        for (;;)
        {
            for (;;)
            {
                List<QueueItem> toPush;
                bool hasActive;
                lock (_runLock)
                {
                    // Paused rows stay queued until started again.
                    // Waiting rows stay in _runQueue: reorderable, pausable.
                    var waiting = _runQueue.Where(q => !q.IsPaused).ToList();
                    toPush = waiting;
                    if (_m.SequentialMode && waiting.Count > 0)
                    {
                        // One-by-one: hold while a previous download is alive.
                        bool held = false;
                        foreach (var a in _activeIds.Keys)
                        {
                            DateTime lastT;
                            if (_stallSince.TryGetValue(a, out var st))
                                lastT = st.T;
                            else if (!_activeSince.TryGetValue(a, out lastT))
                                continue;
                            if ((DateTime.UtcNow - lastT) < GateSkipAfter)
                            {
                                held = true;
                                break;
                            }
                        }
                        toPush = held ? new List<QueueItem>() : waiting.Take(1).ToList();
                    }
                    foreach (var q in toPush)
                        _runQueue.Remove(q);
                    hasActive = _activeIds.Count > 0;
                    if (toPush.Count == 0 && !hasActive)
                        break;
                }
                foreach (var qi in toPush)
                    await PushOneAsync(qi);
                MonitorTick();
                await Task.Delay(1000);
            }
            // Exited inner loop: drained. Late arrivals (enqueued just now)
            // must not get stranded: re-check atomically.
            bool done;
            lock (_runLock)
            {
                // A queue of only paused rows is idle: the worker exits,
                // resume restarts it.
                bool pending = _runQueue.Any(q => !q.IsPaused);
                if (pending || _activeIds.Count > 0)
                {
                    done = false;
                }
                else
                {
                    done = true;
                    _running = false;
                }
            }
            if (done)
            {
                Post(() => { _m.Status = "Queue finished."; _m.EtaText = ""; _m.SpeedText = ""; });
                Post(() => _m.IsSending = false);
                return;
            }
        }
    }

    /// <summary>Full PKG header for the GoldHEN wire format; falls back to library fields.</summary>
    private static PkgInfo BuildPkgInfo(GameItem g)
    {
        try
        {
            using var fs = File.Open(g.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var info = PkgReader.Read(fs);
            if (info != null)
                return info;
        }
        catch { }
        return new PkgInfo
        {
            Title = g.Title,
            ContentId = g.ContentId,
            TitleId = g.TitleId,
            Version = g.Version,
            Platform = g.Platform,
            PackageSize = g.SizeBytes,
            IconData = g.IconData,
        };
    }

    /// <summary>Register + push a single PKG; download is tracked by MonitorTick.</summary>
    private async Task PushOneAsync(QueueItem item)
    {
        string id = IdFor(item.Game);
        lock (_runLock)
        {
            // Fresh (re)push of an idle url: un-revoke (undo Stop) and zero
            // its counter so progress starts clean. If another active row
            // shares the url, keep its running counter.
            if (!_activeIds.Values.Contains(id))
                _server!.ResetServed(id);
        }
        _registry[id] = item.Game.Path;
        _server!.Unrevoke(id);
        string url = _server!.UrlFor(_m.PcIp, id);
        // Cover PNG for the console installer UI (LoopDPI shows icon_url).
        // Patches/DLCs often bundle no icon: use the family's base cover.
        string? iconUrl = null;
        if (EffectiveIcon(item.Game) is { Length: > 0 } icon)
        {
            _server!.RegisterIcon(id, icon);
            iconUrl = _server!.IconUrlFor(_m.PcIp, id);
        }
        Post(() =>
        {
            item.State = "sending";
            item.Message = "pushing…";
            _m.Status = $"Installing PKG: {item.Game.Title}";
        });
        // PS4: trust the IP like DPI does — no detect gate. RPI post
        // first (cheap, raw PKG URL), GoldHEN inject as fallback with the
        // JSON manifest URL in the struct (DPI RegisterJSON protocol:
        // payload fetches the manifest, BGFT downloads pieces[]).
        if (item.Game.IsPs4 || (item.Game.Platform ?? "").StartsWith("PS4"))
        {
            Post(() => { item.Message = "pushing via PS4…"; });
            PkgInfo pkg = BuildPkgInfo(item.Game);
            string method4 = "rpi";
            bool ok4;
            string reply4;
            (ok4, reply4) = await Ps4Installer.PushRpiAsync(_m.PsIp, url, item.Game.Title, iconUrl);
            if (!ok4)
            {
                Post(() => { item.Message = "RPI silent — trying GoldHEN…"; });
                // Multi-piece manifest: BGFT pulls pieces in parallel
                // (4 connections for 1GB+), each served from /pkg/{id}.p{i}.
                // Split by REAL file size: header/scan metadata can be wrong
                // (a 4GB file once read as <256MB and stayed single-piece).
                // If piece registration fails, fall back to the whole-file
                // url (a .p0 url with no registration is a guaranteed 404).
                long realSize;
                try { realSize = new FileInfo(item.Game.Path).Length; }
                catch { realSize = pkg.PackageSize; }
                int n = Ps4Installer.SplitCount(realSize);
                string pieceErr = "";
                _server!.UnregisterPieces(id);
                try { _server!.RegisterPieces(id, item.Game.Path, n); }
                catch (Exception ex) { n = 0; pieceErr = ex.GetType().Name + ": " + ex.Message; }
                _server!.RegisterManifest(id, n > 1
                    ? Ps4Installer.BuildManifest(
                        i => _server!.UrlFor(_m.PcIp, RangeFileServer.PieceId(id, i)),
                        pkg.PackageSize, n, pkg.Digest)
                    : Ps4Installer.BuildManifest(url, pkg.PackageSize, pkg.Digest));
                if (pieceErr.Length > 0)
                {
                    try
                    {
                        File.AppendAllText(
                            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                "PkgSender", "push-debug.log"),
                            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [pieces] id={id} n={n} ERR={pieceErr}\n");
                    }
                    catch { }
                }
                string manifestUrl = _server!.ManifestUrlFor(_m.PcIp, id);
                var g = await Ps4Installer.PushGoldHenAsync(_m.PsIp, _m.PcIp, manifestUrl, pkg, _server!.Port);
                ok4 = g.Ok;
                reply4 = g.Reply;
                method4 = "goldhen";
            }
                try
                {
                    File.AppendAllText(
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                            "PkgSender", "push-debug.log"),
                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{method4}] ok={ok4} url={url} reply={reply4}\n");
                }
                catch { }
                lock (_runLock)
                {
                    if (!ok4)
                    {
                        Post(() =>
                        {
                            item.State = "failed";
                            item.Message = reply4.Length > 120 ? reply4[..120] : reply4;
                            item.CanResume = true;
                            _m.Status = $"PS4 {method4} push failed: {reply4}";
                            UpdateQueueLabel();
                        });
                        return;
                    }
                    _activeIds[item] = id;
                    _activeIdle[item] = 0;
                    _activeSince[item] = DateTime.UtcNow;
                }
                Post(() =>
                {
                    item.Message = $"queued on PS4 ({method4})…";
                    UpdateQueueLabel();
                });
                return;
            }
        int baselineRc = await ConsoleClient.GetInstallRcAsync(_m.PsIp) ?? -999;
        var (ok, reply) = await ConsoleClient.PushAsync(_m.PsIp, url, item.Game.Title, iconUrl);
        lock (_runLock)
        {
            if (!ok)
            {
                Post(() =>
                {
                    item.State = "failed";
                    item.Message = reply.Length > 60 ? reply[..60] : reply;
                    item.CanResume = true;
                    UpdateQueueLabel();
                });
                return;
            }
            _activeIds[item] = id;
            _activeIdle[item] = 0;
            _activeSince[item] = DateTime.UtcNow;
        }
        Post(() =>
        {
            item.Message = "queued on console…";
            UpdateQueueLabel();
        });
        _ = WatchInstallResultAsync(item, baselineRc);
    }

    /// <summary>
    /// The PS5 can refuse a package right after reading its header (wrong base
    /// version, missing base, bad patch...). /api/install only queues the work,
    /// so poll the receiver's last_install_rc and fail the row immediately
    /// instead of letting MonitorTick wait for a download that never starts.
    /// </summary>
    private async Task WatchInstallResultAsync(QueueItem item, int baselineRc)
    {
        try
        {
            DateTime deadline = DateTime.UtcNow.AddMinutes(15);
            bool sawPending = false;
            int delayMs = 250;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(delayMs);
                delayMs = 700;
                bool active;
                lock (_runLock) active = _activeIds.ContainsKey(item);
                if (!active) return;
                int? rcOpt = await ConsoleClient.GetInstallRcAsync(_m.PsIp);
                if (rcOpt == null) continue;
                int rc = rcOpt.Value;
                if (rc == -998) { sawPending = true; continue; }
                if (!sawPending && rc == baselineRc) continue;
                if (rc == 0) return; // accepted; download tracked by MonitorTick
                FailInstallRow(item, rc);
                return;
            }
        }
        catch
        {
        }
    }

    private void FailInstallRow(QueueItem item, int rc)
    {
        lock (_runLock)
        {
            if (!_activeIds.Remove(item)) return;
            _activeIdle.Remove(item);
            _activeSince.Remove(item);
            _stallSince.Remove(item);
            _speedSamples.Remove(item);
        }
        string code = $"0x{(uint)rc:X8}";
        string hint = InstallErrorHint((uint)rc);
        Post(() =>
        {
            item.State = "failed";
            item.Speed = "";
            item.Message = string.IsNullOrEmpty(hint)
                ? $"PS5 refused: {code} — press Reinstall to retry"
                : $"PS5 refused: {code} — {hint}";
            item.CanResume = true;
            item.CanReorder = false;
            _m.Status = $"PS5 refused {item.Game.Title}: {code} — {hint}";
            lock (_runLock)
            {
                if (_activeIds.Count == 0)
                {
                    _m.EtaText = "";
                    _m.SpeedText = "";
                }
            }
            UpdateQueueLabel();
        });
    }

    private static string InstallErrorHint(uint rc) => rc switch
    {
        0x80B21605 => "update/patch rejected: base game missing or wrong base version",
        0x80A3000F => "this update is for a different game",
        0x80A30011 => "installed game is the wrong version for this update",
        0x80A30019 or 0x80B21170 => "update package is invalid or damaged",
        0x80B21167 => "package does not match the game installed on the PS5",
        0x80B2116A => "base game must finish installing first",
        0x80B2116E => "wrong version for the installed game",
        0x80B2116F => "PS5 declined the package (base game may be missing)",
        0x80B21164 => "invalid content id",
        0x80B21104 or 0x80A30002 => "not enough free space on the PS5",
        0x80B21121 => "PS5 is not connected to a network",
        0x80B2100D => "PS5 installer was not ready — try again",
        0x80B2100E => "PS5 installer timed out — try again",
        0x80A30003 => "invalid install parameters",
        0x80020001 => "permission denied by the PS5",
        _ => "install did not start",
    };

    /// <summary>
    /// ▲▼ reorder handles are visible only in PS4 sequential mode and only
    /// on still-queued rows: sent/active/failed/copy rows never show them.
    /// Runs inside UpdateQueueLabel, so it follows every state change.
    /// </summary>
    private void RefreshReorderFlags()
    {
        bool ps4 = _m.SequentialMode;
        foreach (var q in _m.Queue)
            q.CanReorder = ps4 && !q.IsSent && q.State == "queued";
    }

    /// <summary>
    /// Download-complete check with a 1 MiB short-count tolerance: the file
    /// server counts bytes only after a successful socket write, so a client
    /// disconnect on the last chunk can leave the counter up to one buffer
    /// (1 MiB) short of a fully-downloaded file.
    /// </summary>
    private static bool IsDownloaded(long delta, long size)
    {
        if (size <= 0)
            return true;
        if (delta >= size)
            return true;
        return size - delta <= 1024 * 1024;
    }

    /// <summary>
    /// Mark a row sent/finished: green flag, full bar, moved to the bottom
    /// of the queue so active rows stay together on top. Must run on the
    /// UI thread (all call sites are inside Post).
    /// </summary>
    private void MarkSent(QueueItem row, string message)
    {
        row.State = "sent";
        row.Percent = 100;
        row.Speed = "";
        row.Message = message;
        row.IsSent = true;
        row.CanReorder = false;
        int i = _m.Queue.IndexOf(row);
        if (i >= 0 && i < _m.Queue.Count - 1)
            _m.Queue.Move(i, _m.Queue.Count - 1);
        UpdateQueueLabel();
    }

    private static string FormatEta(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            return "calculating…";
        var ts = TimeSpan.FromSeconds(seconds);
        if (ts.TotalHours >= 1)
            return $"≈ {(int)ts.TotalHours}h {ts.Minutes}m left";
        if (ts.TotalMinutes >= 1)
            return $"≈ {(int)ts.TotalMinutes}m {ts.Seconds:D2}s left";
        return $"≈ {(int)ts.TotalSeconds}s left";
    }

    private static string FormatSpeed(double bps)
    {
        if (double.IsNaN(bps) || double.IsInfinity(bps) || bps < 0)
            return "";
        if (bps >= 1024 * 1024 * 1024)
            return $"{bps / 1024 / 1024 / 1024:F1} GB/s";
        if (bps >= 1024 * 1024)
            return $"{bps / 1024 / 1024:F1} MB/s";
        if (bps >= 1024)
            return $"{bps / 1024:F0} KB/s";
        return $"{bps:F0} B/s";
    }

    /// <summary>
    /// Release the bottom speed bar after a copy ends — but never steal it
    /// from a running PKG install (its MonitorTick owns the bar then).
    /// </summary>
    private void ClearCopySpeed()
    {
        bool installActive;
        lock (_runLock)
        {
            installActive = _activeIds.Count > 0;
        }
        if (!installActive)
            Post(() => { _m.SpeedText = ""; _m.EtaText = ""; });
    }

    // Per-row speed samples (sliding ~3s window). Guarded by _runLock.
    private readonly Dictionary<QueueItem, Queue<(DateTime T, long Bytes)>> _speedSamples = new();

    /// <summary>Track one row's served bytes; returns "" until ~1s of samples.</summary>
    private string TrackRowSpeed(QueueItem item, long bytes)
    {
        double speed = -1;
        lock (_runLock)
        {
            if (!_speedSamples.TryGetValue(item, out var q))
            {
                q = new Queue<(DateTime, long)>();
                _speedSamples[item] = q;
            }
            var now = DateTime.UtcNow;
            q.Enqueue((now, bytes));
            while (q.Count > 4)
                q.Dequeue();
            var first = q.Peek();
            double dt = (now - first.T).TotalSeconds;
            if (q.Count >= 2 && dt >= 1)
                speed = Math.Max(0, (bytes - first.Bytes) / dt);
        }
        return speed < 0 ? "" : FormatSpeed(speed);
    }

    private void DropRowSpeed(QueueItem item)
    {
        lock (_runLock)
        {
            _speedSamples.Remove(item);
                _stallSince.Remove(item);
        }
    }

    /// <summary>
    /// Refresh per-file download progress from the server counters. Items the
    /// console fully pulled are marked sent; items it never starts (30 min)
    /// fail honestly instead of hanging the queue.
    /// </summary>
    private void MonitorTick()
    {
        List<(QueueItem Item, string Id, long Delta, long Size)> snap;
        lock (_runLock)
        {
            snap = _activeIds.Select(kv => (kv.Key, kv.Value, 0L, 0L)).ToList();
        }
        var done = new List<QueueItem>();
        var giveUp = new List<QueueItem>();
        var stalled = new List<QueueItem>();
        long totalSize = 0, totalServed = 0;
        foreach (var (item, id, _, _) in snap)
        {
            long size = item.Game.SizeBytes;
            long delta = _server!.ServedFor(id);
            totalSize += size;
            totalServed += Math.Min(delta, size);
            lock (_runLock)
            {
                if (!_activeIds.ContainsKey(item))
                    continue;
                if (IsDownloaded(delta, size))
                {
                    if (++_activeIdle[item] >= 5)
                        done.Add(item);
                }
                else
                {
                    _activeIdle[item] = 0;
                    if (delta == 0 && (DateTime.UtcNow - _activeSince[item]).TotalMinutes >= 30)
                        giveUp.Add(item);
                    else if (delta > 0)
                    {
                        if (!_stallSince.TryGetValue(item, out var st) || st.Bytes != delta)
                            _stallSince[item] = (DateTime.UtcNow, delta);
                        else if ((DateTime.UtcNow - st.T).TotalMinutes >= 10)
                            stalled.Add(item);
                    }
                }
            }
            if (!done.Contains(item) && !giveUp.Contains(item) && !stalled.Contains(item))
            {
                var row = item;
                string rsp = delta == 0 ? "" : TrackRowSpeed(item, delta);
                Post(() =>
                {
                    row.Percent = size <= 0 ? 100 : Math.Min(100, delta * 100.0 / size);
                    row.Message = delta == 0
                        ? "queued on console…"
                        : $"{Program.FormatSize(delta)} / {Program.FormatSize(size)}" +
                          (string.IsNullOrEmpty(rsp) ? "" : $" • {rsp}");
                });
            }
        }
        if (done.Count == 0 && giveUp.Count == 0 && stalled.Count == 0)
        {
            UpdateEta(snap.Count, totalSize, totalServed);
            PassiveProgressTick();
            return;
        }
        lock (_runLock)
        {
            foreach (var item in done.Concat(giveUp).Concat(stalled))
            {
                _activeIds.Remove(item);
                _activeIdle.Remove(item);
                _activeSince.Remove(item);
                _stallSince.Remove(item);
                _speedSamples.Remove(item);
                _stallSince.Remove(item);
            }
        }
        foreach (var item in done)
        {
            var row = item;
            Post(() => MarkSent(row, "sent to console queue"));
        }
        foreach (var item in giveUp)
        {
            var row = item;
            Post(() =>
            {
                row.State = "failed";
                row.Message = "console never pulled it";
                row.CanResume = true;
                UpdateQueueLabel();
            });
        }
        foreach (var item in stalled)
        {
            var row = item;
            Post(() =>
            {
                row.State = "failed";
                row.Message = "download stalled on console — ⟳ Reinstall to retry";
                row.CanResume = true;
                UpdateQueueLabel();
            });
        }
        long remSize = 0, remServed = 0;
        int remCount;
        lock (_runLock)
        {
            remCount = _activeIds.Count;
            foreach (var kv in _activeIds)
            {
                remSize += kv.Key.Game.SizeBytes;
                remServed += Math.Min(_server!.ServedFor(kv.Value), kv.Key.Game.SizeBytes);
            }
        }
        UpdateEta(remCount, remSize, remServed);
        PassiveProgressTick();
    }

    /// <summary>
    /// Display-only progress for rows the console pulls outside the active
    /// set (e.g. resumed on the console while the app parked the row):
    /// shows bytes/speed/bar without touching the state machine — never
    /// blocks or reorders anything.
    /// </summary>
    private readonly Dictionary<QueueItem, long> _passiveLast = new();

    private void PassiveProgressTick()
    {
        List<(QueueItem Row, long Delta, long Size)> passive = new();
        List<QueueItem> rows;
        try { rows = _m.Queue.ToList(); }
        catch { return; }
        lock (_runLock)
        {
            if (_server == null)
                return;
            // Drop samples for rows that left the queue.
            foreach (var k in _passiveLast.Keys.ToList())
                if (!rows.Contains(k))
                    _passiveLast.Remove(k);
            foreach (var q in rows)
            {
                if (q.IsSent || _activeIds.ContainsKey(q))
                    continue;
                if (q.State is not ("queued" or "sending"))
                    continue;
                if (q.Game == null)
                    continue;
                if (!_pathIds.TryGetValue(q.Game.Path, out string? pid) || pid == null)
                    continue;
                long delta = _server.ServedFor(pid);
                // Show only fresh progress: a parked row with old bytes
                // must keep its own message, not a fake "pulling…".
                if (delta > 0 && (!_passiveLast.TryGetValue(q, out long prev) || delta != prev))
                {
                    _passiveLast[q] = delta;
                    passive.Add((q, delta, q.Game.SizeBytes));
                }
            }
        }
        foreach (var (row, delta, size) in passive)
        {
            string rsp = TrackRowSpeed(row, delta);
            Post(() =>
            {
                if (row.IsSent || row.State is not ("queued" or "sending"))
                    return;
                row.Percent = size <= 0 ? 100 : Math.Min(100, delta * 100.0 / size);
                row.Message = $"{Program.FormatSize(delta)} / {Program.FormatSize(size)} (console pulling…)" +
                    (string.IsNullOrEmpty(rsp) ? "" : $" • {rsp}");
                row.Speed = rsp;
            });
        }
    }

    /// <summary>
    /// Overall ETA + speed line for the compact bar (speed from the last
    /// samples of total served bytes). Must be called holding _runLock
    /// only for the remaining-count query — the Post itself is lock-free.
    /// </summary>
    private double _lastSpeed;

    private void UpdateEta(int activeCount, long totalSize, long totalServed)
    {
        string eta, speed;
        if (activeCount == 0)
        {
            eta = "";
            speed = "";
            _lastSpeed = 0;
            _etaLastServed = 0;
            _etaLastTime = DateTime.UtcNow;
        }
        else
        {
            var now = DateTime.UtcNow;
            double dt = (now - _etaLastTime).TotalSeconds;
            if (dt >= 1)
            {
                _lastSpeed = Math.Max(0, (totalServed - _etaLastServed) / dt);
                _etaLastTime = now;
                _etaLastServed = totalServed;
            }
            speed = FormatSpeed(_lastSpeed);
            if (totalSize > 0 && totalServed >= totalSize)
                eta = "finishing…";
            else if (_lastSpeed > 0)
                eta = FormatEta((totalSize - totalServed) / _lastSpeed);
            else
                eta = totalServed > 0 ? "stalled…" : "calculating…";
        }
        Post(() => { _m.EtaText = eta; _m.SpeedText = speed; });
    }

    /// <summary>Called on the UI thread when the console starts pulling a
    /// package from our server without a Send PKG row (web catalog install).</summary>
    private void OnConsolePkgRequest(string id)
    {
        if (string.IsNullOrEmpty(id) || _server == null)
            return;
        var now = DateTime.UtcNow;
        if (_consoleRows.TryGetValue(id, out var existing))
        {
            if (_m.Queue.Contains(existing))
            {
                _consoleLastReq[id] = now;
                return;
            }
            _consoleRows.Remove(id);
            _consoleRowIds.Remove(existing);
            _consoleSpeed.Remove(existing);
            _consoleIdle.Remove(existing);
            _consoleLastReq.Remove(id);
        }
        // Already tracked by a Send PKG / Copy row? Let that path own it.
        lock (_runLock)
        {
            if (_activeIds.Values.Contains(id))
                return;
            foreach (var q in _m.Queue)
            {
                if (q.Game == null)
                    continue;
                if (q.State is not ("queued" or "sending" or "copying" or "console pulling"))
                    continue;
                if (_pathIds.TryGetValue(q.Game.Path, out var qid) && qid == id)
                    return;
            }
        }
        if (!_registry.TryGetValue(id, out string? path) || string.IsNullOrEmpty(path))
            return;
        GameItem? g;
        lock (_runLock)
        {
            g = _all.FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        }
        if (g == null)
            return;
        // Fresh byte counter for this console-initiated pull (the same id may
        // have served an earlier attempt in this session).
        _server.ResetServed(id);
        var row = new QueueItem
        {
            Game = g,
            State = "console pulling",
            Message = "console is pulling (web)…",
            Percent = 0,
            CanResume = false,
        };
        _m.Queue.Add(row);
        _consoleRows[id] = row;
        _consoleRowIds[row] = id;
        _consoleLastReq[id] = now;
        _consoleSpeed[row] = (now, _server.ServedFor(id));
        _consoleIdle[row] = 0;
        UpdateQueueLabel();
    }

    private bool HasActiveSendRows()
    {
        lock (_runLock)
            return _activeIds.Count > 0;
    }

    /// <summary>1s UI tick for console-web (non-Send-PKG) downloads: live
    /// progress bar, per-row speed, bottom speed/ETA, completion + stall.</summary>
    private void ConsoleRowsTick()
    {
        if (_consoleRows.Count == 0 || _server == null)
            return;
        var now = DateTime.UtcNow;
        long totalSize = 0, totalServed = 0;
        var finished = new List<(QueueItem Row, string Id, bool Ok)>();
        foreach (var kv in _consoleRows.ToList())
        {
            string id = kv.Key;
            QueueItem row = kv.Value;
            if (!_m.Queue.Contains(row) || row.Game == null)
            {
                finished.Add((row, id, false)); // removed by user / Clear done
                continue;
            }
            long size = Math.Max(0, row.Game.SizeBytes);
            long delta = Math.Max(0, _server.ServedFor(id));
            long shown = size > 0 ? Math.Min(delta, size) : delta;
            totalSize += size;
            totalServed += shown;
            double speed = 0;
            if (_consoleSpeed.TryGetValue(row, out var prev))
            {
                double dt = (now - prev.T).TotalSeconds;
                long dd = delta - prev.Bytes;
                if (dt >= 0.25 && dd >= 0)
                {
                    speed = dd / dt;
                    _consoleSpeed[row] = (now, delta);
                }
            }
            else
            {
                _consoleSpeed[row] = (now, delta);
            }
            string spd = speed > 0.5 ? FormatSpeed(speed) : "";
            row.State = "console pulling";
            row.Percent = size <= 0 ? 0 : Math.Min(100, delta * 100.0 / size);
            row.Speed = spd;
            if (delta > 0 && size > 0)
                row.Message = $"{Program.FormatSize(shown)} / {Program.FormatSize(size)}" +
                    (spd.Length > 0 ? " • " + spd : "") + " • web";
            else
                row.Message = "console is pulling (web)…";
            if (IsDownloaded(delta, size))
            {
                int idle = _consoleIdle.TryGetValue(row, out var iv) ? iv + 1 : 1;
                _consoleIdle[row] = idle;
                if (idle >= 4)
                    finished.Add((row, id, true));
            }
            else
            {
                _consoleIdle[row] = 0;
                bool recent = _consoleLastReq.TryGetValue(id, out var lastReq) &&
                    (now - lastReq).TotalSeconds < 60;
                if (!recent)
                    finished.Add((row, id, false));
            }
        }
        string? doneTitle = null, failTitle = null;
        foreach (var (row, id, ok) in finished)
        {
            _consoleRows.Remove(id);
            _consoleRowIds.Remove(row);
            _consoleSpeed.Remove(row);
            _consoleIdle.Remove(row);
            _consoleLastReq.Remove(id);
            if (!_m.Queue.Contains(row))
                continue;
            if (ok)
            {
                doneTitle = row.Game?.Title;
                MarkSent(row, "sent to console queue (web)");
            }
            else
            {
                failTitle = row.Game?.Title;
                row.State = "failed";
                row.Speed = "";
                row.Message = "console stopped pulling (web)";
                row.CanResume = false;
                UpdateQueueLabel();
            }
        }
        if (_consoleRows.Count > 0)
        {
            if (!HasActiveSendRows())
                UpdateEta(_consoleRows.Count, totalSize, totalServed);
            var first = _consoleRows.Values.FirstOrDefault(r => r.Game != null && _m.Queue.Contains(r));
            if (first != null)
                _m.Status = $"Console is pulling {first.Game.Title} (web install)…";
        }
        else
        {
            if (!HasActiveSendRows() && !_m.Queue.Any(q => q.State == "copying"))
            {
                _m.SpeedText = "";
                _m.EtaText = "";
            }
            if (!HasActiveSendRows())
            {
                if (doneTitle != null)
                    _m.Status = $"Console downloaded {doneTitle} — check the console.";
                else if (failTitle != null)
                    _m.Status = $"Console stopped pulling {failTitle}.";
            }
        }
    }

    private async Task SendFilesAsync(List<QueueItem> files)
    {
        var settings = AppSettings.Load();
        // Finite timeout so a stalled request surfaces as retry/fail
        // instead of hanging the queue at 0% forever.
        using var client = new ReceiverClient(_m.PsIp, timeoutSeconds: 60);
        using var mgr = new TransferManager(client, settings.ChunkSize);
        string remoteBase = _m.RemoteDir.TrimEnd('/');
        foreach (var q in files)
        {
            string leaf = TitleIdOf(q.Game);
            if (string.IsNullOrWhiteSpace(leaf))
                leaf = Path.GetFileName(q.Game.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string remote = remoteBase + "/" + leaf;
            if (q.Game.IsFolder)
                mgr.EnqueueFolder(q.Game.Path, remote);
            else
                mgr.EnqueueFile(q.Game.Path, remote);
            var qi = q;
            Post(() =>
            {
                qi.State = "queued";
                qi.Message = "waiting…";
            });
        }

        var localOf = new Dictionary<TransferItem, QueueItem>();
        QueueItem? FindRow(TransferItem ti)
        {
            foreach (var cand in files)
            {
                if (cand.Game.IsFolder && ti.LocalPath.StartsWith(cand.Game.Path, StringComparison.OrdinalIgnoreCase))
                    return cand;
                if (!cand.Game.IsFolder && string.Equals(ti.LocalPath, cand.Game.Path, StringComparison.OrdinalIgnoreCase))
                    return cand;
            }
            return null;
        }
        mgr.ItemChanged += ti =>
        {
            Post(() =>
            {
                if (!localOf.TryGetValue(ti, out var qi))
                {
                    qi = FindRow(ti);
                    if (qi == null)
                        return;
                    localOf[ti] = qi;
                }
                qi.State = ti.State switch
                {
                    TransferState.Done => "sent",
                    TransferState.Skipped => "sent",
                    TransferState.Failed => "failed",
                    TransferState.Cancelled => "failed",
                    _ => "sending",
                };
                qi.Message = ti.State switch
                {
                    TransferState.Done => "done",
                    TransferState.Skipped => "already there",
                    TransferState.Active => $"{ti.Percent:F0}% ({Program.FormatSize(ti.Sent)} / {Program.FormatSize(ti.Size)})",
                    _ => ti.Message,
                };
                if (ti.State == TransferState.Active)
                    qi.Percent = ti.Percent;
                else if (ti.State is TransferState.Done or TransferState.Skipped)
                    qi.Percent = 100;
                _m.TotalProgress = mgr.Items.Count == 0 ? 100 :
                    mgr.Items.Average(i => i.State is TransferState.Done or TransferState.Skipped ? 100 : i.Percent);
                UpdateQueueLabel();
            });
        };
        mgr.ProgressChanged += p =>
        {
            Post(() => _m.Status = $"Sending {p.FilesDone}/{p.FilesTotal}: {Path.GetFileName(p.CurrentFile)} " +
                $"({Program.FormatSize(p.DoneBytes)} / {Program.FormatSize(p.TotalBytes)})");
        };

        Post(() => _m.Status = $"Sending {files.Count} item(s) to {_m.RemoteDir}…");
        await mgr.RunAsync();
    }

    private static string TitleIdOf(GameItem g)
    {
        if (!string.IsNullOrWhiteSpace(g.ContentId))
        {
            var m = System.Text.RegularExpressions.Regex.Match(g.ContentId.ToUpperInvariant(), @"(PPSA|PPCS|CUSA)\d{5}");
            if (m.Success)
                return m.Value;
        }
        return "";
    }

    private static string Short(string s) => s.Length > 60 ? s[..60] : s;

    /// <summary>
    /// Translate the receiver's pull reply into an actionable hint:
    /// old payload (no endpoint), TESTONLY build, or unreachable PC.
    /// </summary>
    private static string CopyHint(string reply)
    {
        if (reply.Contains("unknown endpoint"))
            return "console runs an old payload — send the newest ELF first.";
        if (reply.Contains("test build"))
            return "console runs the TESTONLY payload — use the normal ELF.";
        if (reply.Contains("bad url/path"))
            return "receiver refused url/path (" + Short(reply) + ").";
        return Short(reply);
    }

    /// <summary>GitHub release check, mirroring pkg-viewer's check_updates.</summary>
    private async Task CheckUpdatesAsync(bool manual)
    {
        var info = await LoopDPI.Core.UpdateService.FetchLatestAsync(
            includePrereleases: LoopDPI.Core.AppSettings.Load().UpdatePrerelease);
        if (info == null)
        {
            if (manual) _m.Status = "Update check failed (or offline).";
            return;
        }
        bool newer;
        try { newer = LoopDPI.Core.UpdateService.IsNewer(info.Tag, LoopDPI.Core.UpdateService.AppVersion); }
        catch { newer = false; }
        if (newer)
        {
            Post(() =>
            {
                _m.Status = $"Update available: {info.Tag}";
                this.FindControl<Button>("BtnUpdate").Content = "⬆ Update available";
            });
            // Pop the updater dialog both on manual check and on the
            // automatic startup check — otherwise nobody notices.
            var owner = Top as Window;
            if (owner != null)
                await new UpdateDialog(info).ShowDialog(owner);
        }
        else if (manual)
        {
            _m.Status = $"Up to date ({LoopDPI.Core.UpdateService.AppVersion}).";
        }
    }
}
