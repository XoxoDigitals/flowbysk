using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace FlowBrowser;

public partial class MainWindow : Window
{
    const double ChromeHeight = 88;
    double _chromeHeight = 88;
    AppConfig _config = new();
    string _flowUserData = "";
    string _shellUserData = "";
    string _wwwRoot = "";
    string _flowInject = "";
    bool _shellReady;
    bool _flowReady;
    string _shellMode = "full";
    readonly SecretBox _flowCredEmail = new();
    readonly SecretBox _flowCredPassword = new();
    string? _flowCredTarget;
    int _autofillGeneration;
    long _lastAutofillKickMs;
    long _lastTextCaptchaProbeMs;
    int _textCaptchaMisses;
    bool _onGoogleAuth;
    bool _captchaActive;
    /// <summary>Sticky until explicit login-done — keeps overlay across reloads/bounces.</summary>
    bool _authLoginActive;
    /// <summary>0=off, 1=cover, 2=captcha — only transition when this changes.</summary>
    int _authUiMode = -1;
    /// <summary>When true the cover spans only the LEFT half (captcha mode) so the right-side reCAPTCHA stays usable.</summary>
    bool _authCoverHalf = false;
    Window? _authCoverWindow;
    TextBlock? _authCoverTitleText;
    TextBlock? _authCoverSubText;
    bool _toolTransitionCoverActive;
    bool _flowNavigationInProgress;
    int _workspaceLoadGen;
    bool _flowCredImageOnly;
    string _activeFlowServerId = "";
    string _flowCredServerId = "";
    bool _switchingCookieProfile;
    readonly Dictionary<string, List<SavedCookieDto>> _flowServerCookies = new(StringComparer.OrdinalIgnoreCase);

    sealed class SavedCookieDto
    {
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
        public string Domain { get; set; } = "";
        public string Path { get; set; } = "/";
        public DateTime Expires { get; set; }
        public bool IsSession { get; set; }
        public bool IsHttpOnly { get; set; }
        public bool IsSecure { get; set; }
        public string SameSite { get; set; } = "Lax";
    }
    DispatcherTimer? _toolTransitionTimer;
    DispatcherTimer? _authCoverPinTimer;
    DispatcherTimer? _flowOverlayMaxTimer;
    DispatcherTimer? _captureGuardTimer;
    readonly CredChannelHost _credChannel = new();
    /// <summary>Max time sticky cover may stay up after landing on Flow workspace.</summary>
    static readonly TimeSpan FlowOverlayMaxHold = TimeSpan.FromSeconds(10);

    const int AuthUiOff = 0;
    const int AuthUiCover = 1;
    const int AuthUiCaptcha = 2;

    /// <summary>DEBUG: leave Google login visible — no sticky cover / captcha banner.</summary>
    const bool DebugDisableAuthOverlay = false;
    /// <summary>DEBUG: fill fields only — never auto-click Next / CDP clicks.</summary>
    const bool DebugFillOnlyNoClicks = false;

    static readonly IntPtr HwndaTop = new(0);
    const uint SwpNomove = 0x0002;
    const uint SwpNosize = 0x0001;
    const uint SwpNoactivate = 0x0010;

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    // Exclude the window from screen capture / taskbar thumbnails / Aero Peek / recordings,
    // so hovering the taskbar (or Alt+Tab / Task View / screenshot tools / screen-share) can
    // never reveal the shared Google account sign-in page underneath the auth cover.
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    const uint WdaMonitor = 0x00000001;          // content blanked in captures (Win7+)
    const uint WdaExcludeFromCapture = 0x00000011; // omitted from capture entirely (Win10 2004+)

    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    const uint WdaNone = 0x00000000; // capture allowed

    static void ApplyCaptureProtection(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            // Capture protection DISABLED by request — the app is screenshot/recording friendly.
            // Credentials during login are still hidden because the auth overlay covers them in the
            // rendered frame (so any screenshot/recording shows the "Please wait" cover, not creds).
            // Actively clear any display affinity in case it was set earlier.
            SetWindowDisplayAffinity(hwnd, WdaNone);
            _ = WdaExcludeFromCapture; _ = WdaMonitor;
        }
        catch { /* best effort */ }
    }

    // Shared delegate instance so the GC never collects it while native code holds a pointer.
    static readonly EnumWindowsProc _applyProtectionToChild = (child, _) =>
    {
        ApplyCaptureProtection(child);
        return true;
    };

    // Apply capture exclusion to the top-level window AND every descendant HWND.
    // WebView2 renders into its own child windows (Chrome_WidgetWin_*), and it may
    // create fresh ones on navigation; protecting only the parent leaves a brief,
    // capturable gap (taskbar thumbnail / Aero Peek) during rapid restore/minimize.
    static void ApplyCaptureProtectionDeep(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        ApplyCaptureProtection(hwnd);
        try { EnumChildWindows(hwnd, _applyProtectionToChild, IntPtr.Zero); }
        catch { /* best effort */ }
    }

    // Re-apply synchronously while the window is changing state, BEFORE DWM composites
    // the new frame for a thumbnail/preview — this closes the few-ms flash seen when the
    // taskbar button is clicked rapidly (minimize/restore storms).
    IntPtr CaptureProtectionWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case 0x0005: // WM_SIZE
            case 0x0006: // WM_ACTIVATE
            case 0x0018: // WM_SHOWWINDOW
            case 0x0047: // WM_WINDOWPOSCHANGED
            case 0x0086: // WM_NCACTIVATE
                ApplyCaptureProtectionDeep(hwnd);
                // Keep the opaque auth cover glued over the WebView2 during the state
                // change itself, so a fast restore can't reveal the page underneath.
                if (_authUiMode == AuthUiCover && WindowState != WindowState.Minimized)
                    PinAuthCoverAboveWebView();
                break;
        }
        return IntPtr.Zero;
    }

    void HookCaptureProtection(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            ApplyCaptureProtectionDeep(hwnd);
            HwndSource.FromHwnd(hwnd)?.AddHook(CaptureProtectionWndProc);
        }
        catch { /* ignore */ }
    }

    // ITaskbarList: remove/add the taskbar button WITHOUT recreating the HWND (so WebView2 and the
    // capture protection stay intact). During Google login the button is removed entirely, so there
    // is no taskbar thumbnail to leak and no icon to rapid-click into a minimize/restore storm.
    [ComImport, Guid("56FDF342-FD6D-11D0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
    }

    [ComImport, Guid("56FDF344-FD6D-11D0-958A-006097C9A090")]
    class CTaskbarList { }

    bool _taskbarButtonShown = true;

    void SetTaskbarButton(bool visible)
    {
        if (_taskbarButtonShown == visible) return;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var tbl = (ITaskbarList)new CTaskbarList();
            tbl.HrInit();
            if (visible) tbl.AddTab(hwnd); else tbl.DeleteTab(hwnd);
            System.Runtime.InteropServices.Marshal.ReleaseComObject(tbl);
            _taskbarButtonShown = visible;
        }
        catch { /* best effort */ }
    }

    readonly ZexTtsService _zexTts = new();

    public MainWindow()
    {
        InitializeComponent();
        // Set the in-window auth-cover copy from obfuscated literals so the plaintext
        // isn't compiled into BAML / sitting in the binary.
        try
        {
            AuthCoverXamlTitle.Text = MemGuard.Ob("D8pwhiLzSECoVfPUYdWc0vo=");
            AuthCoverXamlSub.Text = MemGuard.Ob("HdZjhyb8WwmyGsGbZ9wSN3zPeI8i8w8Johr0gWbVFzw7jTe4J/hOE7Qa8ZVhz1A=");
        }
        catch { /* non-fatal cosmetic */ }
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { /* ignore */ }
            }
        };
        SourceInitialized += (_, _) =>
        {
            // Deep (whole window tree) + a message hook that re-applies during state changes,
            // so rapid taskbar minimize/restore can't flash the content in a thumbnail.
            HookCaptureProtection(this);
            // Remove from the taskbar until Google login completes — no taskbar button means no
            // thumbnail to leak and no icon to rapid-click into a minimize/restore storm.
            _taskbarButtonShown = true; // starts in taskbar per XAML; flip it off now
            SetTaskbarButton(false);
            // Safety net: new WebView2 child windows (created on navigation) inherit protection
            // within one tick, and anything that silently drops affinity is restored.
            try
            {
                _captureGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _captureGuardTimer.Tick += (_, _) =>
                {
                    try { ApplyCaptureProtectionDeep(new WindowInteropHelper(this).Handle); } catch { /* ignore */ }
                    if (_authCoverWindow != null)
                        try { ApplyCaptureProtectionDeep(new WindowInteropHelper(_authCoverWindow).Handle); } catch { /* ignore */ }
                };
                _captureGuardTimer.Start();
            }
            catch { /* ignore */ }
        };
        LocationChanged += (_, _) => SyncAuthCoverBounds();
        SizeChanged += (_, _) => SyncAuthCoverBounds();
        Activated += (_, _) =>
        {
            if (_authUiMode == AuthUiCover)
                PinAuthCoverAboveWebView();
        };
        Deactivated += (_, _) =>
        {
            // While the auth cover is active, KEEP it topmost even on deactivation. During
            // auto-login Google repeatedly steals focus (CDP clicks, field focus, redirects);
            // dropping Topmost on each flicker let the page flash through for a few ms. Only
            // release topmost when the cover is not in use.
            if (_authCoverWindow != null && _authUiMode != AuthUiCover && _authUiMode != AuthUiCaptcha)
                _authCoverWindow.Topmost = false;
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                // Do NOT Hide() the cover here. As an owned window it is minimized and
                // restored in lockstep with this window by the OS, with zero Show()
                // latency — that latency is exactly what let a restore flash the Google
                // page for a few ms. Just drop Topmost so it can't float while minimized.
                if (_authUiMode == AuthUiCover && _authCoverWindow != null)
                    _authCoverWindow.Topmost = false;
                else
                    HideAuthCoverWindow();
            }
            else
            {
                ApplyAuthOverlayState();
                // Re-pin immediately on restore (ApplyAuthOverlayState posts via the
                // dispatcher; this closes the synchronous gap).
                if (_authUiMode == AuthUiCover)
                    PinAuthCoverAboveWebView();
            }
        };
        Loaded += async (_, _) => await InitAsync();
        Closing += (_, _) =>
        {
            CloseWorkflowWindow();
            // Keep durable WebView profiles (Google cookies). Only wipe extracted www temp.
            WwwExtractor.WipeTempWww();
        };
    }

    async Task InitAsync()
    {
        try
        {
            await Task.Run(() =>
            {
                // Purge old TEMP GUID profiles BEFORE extracting www (ui-* must stay afterward)
                RuntimeProfiles.CleanupLegacyTempProfiles();

                _wwwRoot = WwwExtractor.ResolveWwwRoot();
                // Load flow-inject directly from encrypted in-memory vault (never left on disk)
                _flowInject = WwwExtractor.ReadEmbeddedText("scripts/flow-inject.js")
                    ?? File.ReadAllText(Path.Combine(_wwwRoot, "scripts", "flow-inject.js")).TrimStart('\uFEFF');
                LoadVeoContentBundle();

                // v6.1+: durable LocalAppData profiles + session.bin (cookies survive close)
                DataPaths.EnsureDurableProfiles();
                DataPaths.MigrateFromLegacy();
                _config = AppConfig.Load();
                if (_config.ActiveServer.HasValue && _config.ActiveServer.Value.ValueKind == JsonValueKind.Object)
                {
                    if (_config.ActiveServer.Value.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                        _flowCredServerId = idEl.GetString() ?? "";
                    if (_config.ActiveServer.Value.TryGetProperty("imageOnly", out var ioEl) &&
                        (ioEl.ValueKind == JsonValueKind.True || ioEl.ValueKind == JsonValueKind.False))
                        _flowCredImageOnly = ioEl.GetBoolean();
                }
                _shellUserData = RuntimeProfiles.CreateShell();
                _flowUserData = RuntimeProfiles.CreateFlow();
                Directory.CreateDirectory(_shellUserData);
                Directory.CreateDirectory(_flowUserData);
                LoadSavedFlowServerCookiesFromDisk();
            });

            const string bgFlags = "--disable-background-timer-throttling --disable-backgrounding-occluded-windows --disable-renderer-backgrounding";
            const string chromeUaArg = "--user-agent=\"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36\"";
            var shellOpts = new CoreWebView2EnvironmentOptions(additionalBrowserArguments: bgFlags);
            var flowOpts = new CoreWebView2EnvironmentOptions(additionalBrowserArguments: chromeUaArg)
            {
                AreBrowserExtensionsEnabled = true
            };
            var shellEnvTask = CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: _shellUserData,
                options: shellOpts);
            var flowEnvTask = CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: _flowUserData,
                options: flowOpts);

            var shellEnv = await shellEnvTask;
            var flowEnv = await flowEnvTask;
            _shellEnv = shellEnv;
            _flowEnv = flowEnv;

            await Task.WhenAll(
                ShellView.EnsureCoreWebView2Async(shellEnv),
                FlowView.EnsureCoreWebView2Async(flowEnv));

            // WebView2 host child windows now exist — protect the whole tree immediately.
            try { ApplyCaptureProtectionDeep(new WindowInteropHelper(this).Handle); } catch { /* ignore */ }

            ConfigureShell();
            _shellReady = true;
            SetShellMode("full");

            await ConfigureFlowAsync();
            _flowReady = true;

            // Navigate ShellView once FlowView and its injection scripts are 100% ready
            ShellView.CoreWebView2.Navigate("https://app.flowbrowser.localhost/ui/app-shell.html");
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[InitAsync] fatal: " + ex);
            try
            {
                MessageBox.Show(
                    "Flow Browser failed to start:\n\n" + ex.Message,
                    "Flow Browser",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch { /* ignore */ }
            try { Close(); } catch { /* ignore */ }
        }
    }

    void ConfigureShell()
    {
        var core = ShellView.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        // Suppress native alert/confirm — clipped in frameless window (use in-app modal instead)
        core.ScriptDialogOpening += (_, e) =>
        {
            var deferral = e.GetDeferral();
            try
            {
                if (e.Kind == CoreWebView2ScriptDialogKind.Alert)
                    e.Accept();
                // Confirm/Prompt: no Accept → Cancel
            }
            finally
            {
                deferral.Complete();
            }
        };
        core.WebMessageReceived += Shell_WebMessageReceived;
        core.SetVirtualHostNameToFolderMapping(
            "app.flowbrowser.localhost",
            _wwwRoot,
            CoreWebView2HostResourceAccessKind.Allow);
        // Keep legacy mapping for any leftover absolute links during upgrade.
        core.SetVirtualHostNameToFolderMapping(
            "flowbrowser.local",
            _wwwRoot,
            CoreWebView2HostResourceAccessKind.Allow);
    }

    async Task LoadFlowExtensionsAsync(CoreWebView2 core)
    {
        try
        {
            var extDir = Path.Combine(_wwwRoot, "extensions", "rektcaptcha");
            if (!Directory.Exists(extDir) || !File.Exists(Path.Combine(extDir, "manifest.json")))
                return;

            var existing = await core.Profile.GetBrowserExtensionsAsync();
            foreach (var ext in existing)
            {
                if (string.Equals(ext.Name, "rektCaptcha: reCaptcha Solver", StringComparison.OrdinalIgnoreCase))
                {
                    try { await ext.RemoveAsync(); } catch { /* ignore */ }
                }
            }

            var loaded = await core.Profile.AddBrowserExtensionAsync(extDir);
            Debug.WriteLine("[Extensions] Loaded: " + loaded.Name + " (" + loaded.Id + ")");
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[Extensions] LoadFlowExtensionsAsync error: " + ex.Message);
        }
    }

    async Task ConfigureFlowAsync()
    {
        var core = FlowView.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        // Never allow F12 / DevTools on the Google/Flow view (password leak).
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;

        ApplyChromeUserAgent(core);
        core.WebMessageReceived += Flow_WebMessageReceived;
        await LoadFlowExtensionsAsync(core);

        core.SetVirtualHostNameToFolderMapping(
            "app.flowbrowser.localhost",
            _wwwRoot,
            CoreWebView2HostResourceAccessKind.Allow);
        core.SetVirtualHostNameToFolderMapping(
            "flowbrowser.local",
            _wwwRoot,
            CoreWebView2HostResourceAccessKind.Allow);

        // Port of Electron webRequest.onCompleted — drives credit deduction
        core.WebResourceResponseReceived += (_, e) =>
        {
            try
            {
                var uri = e.Request?.Uri ?? "";
                if (string.IsNullOrWhiteSpace(uri)) return;
                var u = uri.ToLowerInvariant();
                var looksGen =
                    u.Contains("batchgenerate") ||
                    u.Contains("batch_generate") ||
                    u.Contains("generatevideo") ||
                    u.Contains("generateimage") ||
                    u.Contains("aisandbox") ||
                    (u.Contains("/operations/") &&
                     string.Equals(e.Request.Method, "GET", StringComparison.OrdinalIgnoreCase));
                if (!looksGen) return;

                var status = e.Response?.StatusCode ?? 0;
                if (status != 0 && status != 200) return;

                PostToFlow(new
                {
                    type = "toGuest",
                    channel = "flow:generation-network-completed",
                    data = new { url = uri, method = e.Request.Method }
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine("WebResourceResponseReceived: " + ex.Message);
            }
        };

        // Nav lock is MAIN-FRAME only. Never filter WebResourceRequested / fetch / XHR /
        // images / scripts — those must stay fully enabled app-wide.
        // Iframes: never cancel (recaptcha widgets load in frames).
        core.FrameNavigationStarting += (_, e) =>
        {
            // Intentionally do not cancel — background frame requests stay open
        };

        core.NavigationStarting += (_, e) =>
        {
            var uri = e.Uri ?? "";
            var cur = FlowView.CoreWebView2?.Source ?? "";

            // Captcha / recaptcha surfaces: allow any main-frame helper navigation
            // (recaptcha.net, youtube checkConnection, …) so the widget is not blanked.
            if (_captchaActive || IsCaptchaUnlockUrl(uri) || IsCaptchaUnlockUrl(cur))
            {
                UpdateAuthOverlayFromUrl(uri);
                PostToShell(new
                {
                    type = "flow-event",
                    @event = "did-start-loading",
                    url = uri
                });
                return;
            }

            // Top-level page navigation allowlist only (Flow + Gemini + Studio + Google login)
            if (!IsAllowedFlowNavigation(uri))
            {
                e.Cancel = true;
                Debug.WriteLine("[NavLock] blocked top-level: " + uri);
                // During an active Google sign-in OR when already on a valid workspace page, NEVER force-redirect to Flow.
                if (_authLoginActive || _captchaActive || IsGoogleAuthRelatedUrl(cur) || IsFlowWorkspaceUrl(cur))
                {
                    Debug.WriteLine("[NavLock] keep current page after blocking: " + uri);
                    return;
                }
                var fallback = string.IsNullOrWhiteSpace(_flowCredTarget)
                    ? "https://flow.google.com/"
                    : _flowCredTarget!;
                if (!string.Equals(uri, fallback, StringComparison.OrdinalIgnoreCase))
                    _ = NavigateFlowSafeAsync(fallback);
                return;
            }

            _flowNavigationInProgress = !IsAboutBlank(uri);
            _workspaceLoadGen++;
            UpdateAuthOverlayFromUrl(uri, isCompleted: false);
            PostToShell(new
            {
                type = "flow-event",
                @event = "did-start-loading",
                url = uri
            });
        };
        core.NavigationCompleted += (_, e) =>
        {
            var url = core.Source ?? "";
            // Ignore aborted/cancelled navigations (common when switching URLs or shell mode)
            if (!e.IsSuccess)
            {
                var status = e.WebErrorStatus;
                if (status == CoreWebView2WebErrorStatus.OperationCanceled ||
                    status == CoreWebView2WebErrorStatus.ConnectionAborted)
                {
                    var cancelGen = _workspaceLoadGen;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(650);
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (cancelGen != _workspaceLoadGen) return;
                            var curSrc = FlowView.CoreWebView2?.Source ?? "";
                            if (IsFlowWorkspaceUrl(curSrc) && !IsGoogleAuthRelatedUrl(curSrc) && !IsAboutBlank(curSrc))
                            {
                                _ = VerifyAndCompleteWorkspaceLoadAsync(curSrc, ++_workspaceLoadGen);
                            }
                        });
                    });
                    return;
                }
                _flowNavigationInProgress = false;
                _toolTransitionTimer?.Stop();
                _toolTransitionTimer = null;
                _toolTransitionCoverActive = false;
                _authLoginActive = false;
                _onGoogleAuth = false;
                _captchaActive = false;
                ApplyAuthOverlayState();
                PostToShell(new
                {
                    type = "flow-event",
                    @event = "did-fail-load",
                    url,
                    errorCode = (int)status,
                    errorDescription = status.ToString()
                });
                return;
            }
            UpdateAuthOverlayFromUrl(url, isCompleted: true);
            NotifyBulkFlowUrl(url);
            PostToShell(new { type = "flow-event", @event = "did-navigate", url });
            PostToShell(new { type = "flow-event", @event = "did-finish-load", url });
            PostToShell(new { type = "flow-event", @event = "dom-ready", url });
            if (_flowReady && FlowView.CoreWebView2 != null)
            {
                var imgFlag = _flowCredImageOnly ? "true" : "false";
                var srvStr = JsString(!string.IsNullOrWhiteSpace(_flowCredServerId) ? _flowCredServerId : _activeFlowServerId);
                _ = FlowView.CoreWebView2.ExecuteScriptAsync(
                    $"try {{ if (window.__flowSetImageOnlyMode) window.__flowSetImageOnlyMode({imgFlag}, {srvStr}); }} catch(e) {{}}");
            }
            if (IsFlowWorkspaceUrl(url) && !IsGoogleAuthRelatedUrl(url) && !IsAboutBlank(url))
            {
                _ = VerifyAndCompleteWorkspaceLoadAsync(url, ++_workspaceLoadGen);
            }
            else
            {
                _flowNavigationInProgress = false;
            }
            if (!string.IsNullOrWhiteSpace(_activeFlowServerId) && !_switchingCookieProfile)
            {
                _ = SaveCurrentFlowCookiesForServerAsync(_activeFlowServerId);
            }
            _ = ProbeGoogleTextCaptchaAsync(url);
            _ = TryHostGoogleAutofillAsync(url);
        };
        core.HistoryChanged += (_, _) =>
        {
            var url = core.Source ?? "";
            UpdateAuthOverlayFromUrl(url, isCompleted: false);
            NotifyBulkFlowUrl(url);
            PostToShell(new { type = "flow-event", @event = "did-navigate-in-page", url });
            PostToShell(new { type = "flow-event", @event = "page-title-updated", url });
            if (_flowReady && FlowView.CoreWebView2 != null)
            {
                var imgFlag = _flowCredImageOnly ? "true" : "false";
                var srvStr = JsString(!string.IsNullOrWhiteSpace(_flowCredServerId) ? _flowCredServerId : _activeFlowServerId);
                _ = FlowView.CoreWebView2.ExecuteScriptAsync(
                    $"try {{ if (window.__flowSetImageOnlyMode) window.__flowSetImageOnlyMode({imgFlag}, {srvStr}); }} catch(e) {{}}");
            }
            if (!_flowNavigationInProgress &&
                (_toolTransitionCoverActive || _authLoginActive || _onGoogleAuth) &&
                IsFlowWorkspaceUrl(url) && !IsGoogleAuthRelatedUrl(url) && !IsAboutBlank(url))
            {
                _ = VerifyAndCompleteWorkspaceLoadAsync(url, ++_workspaceLoadGen);
            }
            if (!string.IsNullOrWhiteSpace(_activeFlowServerId) && !_switchingCookieProfile)
            {
                _ = SaveCurrentFlowCookiesForServerAsync(_activeFlowServerId);
            }
            _ = ProbeGoogleTextCaptchaAsync(url);
            _ = TryHostGoogleAutofillAsync(url);
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (string.IsNullOrWhiteSpace(e.Uri) || !e.Uri.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                return;
            var cur = FlowView.CoreWebView2?.Source ?? "";
            // Captcha: allow any popup. Otherwise only allowlisted top-level destinations.
            if (_captchaActive || IsCaptchaUnlockUrl(e.Uri) || IsCaptchaUnlockUrl(cur) || IsAllowedFlowNavigation(e.Uri))
            {
                core.Navigate(e.Uri);
                return;
            }
            Debug.WriteLine("[NavLock] blocked popup: " + e.Uri);
            // During Google sign-in / TOTP or when already on a valid workspace tool, never yank the tab to Flow.
            if (_authLoginActive || _captchaActive || IsGoogleAuthRelatedUrl(cur) || IsFlowWorkspaceUrl(cur))
            {
                Debug.WriteLine("[NavLock] skip popup fallback");
                return;
            }
            var fallback = string.IsNullOrWhiteSpace(_flowCredTarget)
                ? "https://flow.google.com/"
                : _flowCredTarget!;
            core.Navigate(fallback);
        };
        core.DownloadStarting += (_, e) =>
        {
            ApplyVeoDownloadPath(e);
            var name = e.ResultFilePath;
            try { name = Path.GetFileName(e.ResultFilePath); } catch { /* ignore */ }
            var initialTotal = (long)(e.DownloadOperation.TotalBytesToReceive ?? 0);
            PostToShell(new
            {
                type = "download",
                phase = "started",
                data = new { filename = name, totalBytes = initialTotal, receivedBytes = 0L, savePath = e.ResultFilePath }
            });
            e.DownloadOperation.BytesReceivedChanged += (op, __) =>
            {
                try
                {
                    var d = (CoreWebView2DownloadOperation)op!;
                    PostToShell(new
                    {
                        type = "download",
                        phase = "progress",
                        data = new
                        {
                            filename = Path.GetFileName(d.ResultFilePath),
                            receivedBytes = d.BytesReceived,
                            totalBytes = (long)(d.TotalBytesToReceive ?? 0),
                            savePath = d.ResultFilePath
                        }
                    });
                }
                catch { /* ignore */ }
            };
            e.DownloadOperation.StateChanged += (op, __) =>
            {
                var d = (CoreWebView2DownloadOperation)op!;
                if (d.State == CoreWebView2DownloadState.Completed)
                {
                    var finalPath = EnsureDownloadedFileExtension(d.ResultFilePath);
                    _pendingDirectDownloadTcs?.TrySetResult(finalPath);
                    PostToShell(new
                    {
                        type = "download",
                        phase = "completed",
                        data = new
                        {
                            filename = Path.GetFileName(finalPath),
                            savePath = finalPath,
                            receivedBytes = d.BytesReceived,
                            totalBytes = (long?)d.TotalBytesToReceive ?? d.BytesReceived
                        }
                    });
                }
                else if (d.State == CoreWebView2DownloadState.Interrupted)
                {
                    _pendingDirectDownloadTcs?.TrySetResult(null);
                    PostToShell(new
                    {
                        type = "download",
                        phase = "failed",
                        data = new { filename = Path.GetFileName(d.ResultFilePath), state = "interrupted" }
                    });
                }
            };
        };

        // In-WebView cover injected at document-create — present from the FIRST paint of every
        // Google page, so there is no navigation gap and no EXE-window focus/z-order flash. It
        // covers the credential-entry pages (email / password / TOTP, where automation types
        // secrets) and AUTO-LIFTS on interactive pages (captcha / "choose how to sign in"), where
        // the user must act and the EXE half-cover takes over. Belt-and-suspenders with the EXE cover.
        await core.AddScriptToExecuteOnDocumentCreatedAsync(FlowCoverScript);
        await core.AddScriptToExecuteOnDocumentCreatedAsync(_flowInject);
    }

    const string FlowCoverScript = @"(function(){
  if (window.__flowCoverInit) return; window.__flowCoverInit = true;
  var ID='__flow_cover_v9';
  function mk(){
    var d=document.getElementById(ID);
    if(d) return d;
    d=document.createElement('div'); d.id=ID;
    d.setAttribute('style','position:fixed;left:0;top:0;right:0;bottom:0;width:100vw;height:100vh;z-index:2147483647;background:#020617;display:none;align-items:center;justify-content:center;font-family:system-ui,Segoe UI,Arial,sans-serif;color:#F8FAFC;pointer-events:none');
    d.innerHTML='<div style=""text-align:center;max-width:420px;padding:24px"">'
      +'<div style=""font-size:22px;font-weight:700;margin-bottom:8px"">Signing you in…</div>'
      +'<div style=""font-size:14px;color:#94A3B8"">Please wait while we securely sign you in.</div></div>';
    (document.body||document.documentElement).appendChild(d);
    return d;
  }
  function isAuthHost(){var h=location.hostname||'';return /(^|\.)accounts\.google\.com$/.test(h)||/(^|\.)accounts\.youtube\.com$/.test(h);}
  function needsUser(){
    // Lift ONLY for a real captcha the user must physically type. Everything else — including the
    // selection / passkey / 'choose how to sign in' pages — stays covered, because those still show
    // the account email, which must never flash (thumbnail or restore). Auto-login clicks through
    // them under the cover via CDP, which does not need the page visible.
    try{
      var rc=document.querySelector('iframe[src*=""recaptcha""], #captchaimg, img[src*=""captcha"" i], img[alt*=""captcha"" i]');
      if(rc){var r=rc.getBoundingClientRect(); if(r.width>20&&r.height>20) return true;}
      var tin=document.querySelector('input[name=""ca""], input#ca, input#captcha, input[name=""captcha"" i]');
      if(tin){var rr=tin.getBoundingClientRect(); if(rr.width>20&&rr.height>10) return true;}
    }catch(e){}
    return false;
  }
  var forced=null;
  window.__flowSetCover=function(v){ forced=(v===null?null:!!v); apply(); };
  function apply(){ try{ var d=mk(); var show=(forced!==null)?forced:(isAuthHost()&&!needsUser()); d.style.display=show?'flex':'none'; if(show) (document.body||document.documentElement).appendChild(d); }catch(e){} }
  mk(); apply();
  try{ new MutationObserver(apply).observe(document.documentElement,{childList:true,subtree:true}); }catch(e){}
  setInterval(apply,50);
  document.addEventListener('DOMContentLoaded',function(){ mk(); apply(); });
})();";

    void ApplyChromeUserAgent(CoreWebView2 core)
    {
        try
        {
            const string chromeUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
            if (!string.Equals(core.Settings.UserAgent, chromeUa, StringComparison.Ordinal))
                core.Settings.UserAgent = chromeUa;

            const string chromeFull = "131.0.6778.205";
            const string chromeMajor = "131";

            var cdpPayload = JsonSerializer.Serialize(new
            {
                userAgent = chromeUa,
                platform = "Win32",
                userAgentMetadata = new
                {
                    brands = new object[]
                    {
                        new { brand = "Google Chrome", version = chromeMajor },
                        new { brand = "Chromium", version = chromeMajor },
                        new { brand = "Not_A Brand", version = "24" }
                    },
                    fullVersionList = new object[]
                    {
                        new { brand = "Google Chrome", version = chromeFull },
                        new { brand = "Chromium", version = chromeFull },
                        new { brand = "Not_A Brand", version = "24.0.0.0" }
                    },
                    fullVersion = chromeFull,
                    platform = "Windows",
                    platformVersion = "15.0.0",
                    architecture = "x86",
                    model = "",
                    mobile = false,
                    bitness = "64",
                    wow64 = false
                }
            });
            _ = core.CallDevToolsProtocolMethodAsync("Emulation.setUserAgentOverride", cdpPayload);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[ChromeUA] error: " + ex.Message);
        }
    }

    void SetShellMode(string mode)
    {
        _shellMode = mode;
        Dispatcher.Invoke(() =>
        {
            if (_shellMode == "full")
            {
                if (_bulkPanelOpen)
                {
                    _bulkPanelOpen = false;
                    PostToShell(new { type = "bulk-panel-state", open = false });
                }
                // WebView2 uses native HWNDs — ZIndex cannot cover Flow. Hide it while overlays show.
                // Preserve _toolTransitionCoverActive / _authLoginActive so returning to 'chrome'
                // (e.g. after closing confirm modal or downloads drawer) restores the cover immediately.
                FlowView.Visibility = Visibility.Collapsed;
                BulkView.Visibility = Visibility.Collapsed;
                ShellView.Height = double.NaN;
                ShellView.VerticalAlignment = VerticalAlignment.Stretch;
                ShellView.Margin = new Thickness(0);
                Panel.SetZIndex(ShellView, 10);
                Panel.SetZIndex(FlowView, 1);
                SyncOverlayMargins();
                StopAuthCoverPinTimer();
                HideAuthCoverWindow();
                ApplyAuthOverlayState(); // hides cover while full; sticky flags kept for chrome return
            }
            else
            {
                ShellView.Height = _chromeHeight;
                ShellView.VerticalAlignment = VerticalAlignment.Top;
                ShellView.Margin = new Thickness(0);
                Panel.SetZIndex(ShellView, 10);
                Panel.SetZIndex(FlowView, 1);
                SyncBulkLayout();
                ApplyAuthOverlayState();
                FlowView.Visibility = Visibility.Visible;
                SyncAuthCoverBounds();
                PinAuthCoverAboveWebView();
            }
        });
    }

    static bool IsGoogleRecoveryOrResetUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var u = url.ToLowerInvariant();
        return u.Contains("/signin/recovery")
               || u.Contains("/accountrecovery")
               || u.Contains("/findyouraccount")
               || u.Contains("/passwordreset")
               || u.Contains("/signin/usernamerecovery");
    }

    static bool IsGoogleAuthUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (IsGoogleRecoveryOrResetUrl(url)) return false;
        try
        {
            var host = new Uri(url).Host;
            return host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase)
                   || host.EndsWith(".accounts.google.com", StringComparison.OrdinalIgnoreCase)
                   || host.Equals("accounts.youtube.com", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return url.Contains("accounts.google.com", StringComparison.OrdinalIgnoreCase);
        }
    }

    static bool IsFlowWorkspaceUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        try
        {
            var host = new Uri(url).Host.ToLowerInvariant();
            return host == "flow.google.com"
                   || host.EndsWith(".flow.google.com")
                   || host == "labs.google"
                   || host.EndsWith(".labs.google")
                   || host == "gemini.google.com"
                   || host.EndsWith(".gemini.google.com")
                   || host == "bard.google.com"
                   || host == "aistudio.google.com"
                   || host == "app.flowbrowser.localhost"
                   || host == "flowbrowser.local";
        }
        catch
        {
            var u = url.ToLowerInvariant();
            return u.Contains("flow.google.com")
                   || u.Contains("labs.google")
                   || u.Contains("gemini.google.com")
                   || u.Contains("app.flowbrowser.localhost")
                   || u.Contains("flowbrowser.local");
        }
    }

    /// <summary>
    /// Extra Google hosts/paths that appear mid sign-in (AccountChooser, legacy ServiceLogin).
    /// </summary>
    static bool IsGoogleAuthRelatedUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (IsGoogleRecoveryOrResetUrl(url)) return false;
        if (IsGoogleAuthUrl(url)) return true;
        try
        {
            var uri = new Uri(url);
            var host = uri.Host.ToLowerInvariant();
            var path = (uri.AbsolutePath ?? "").ToLowerInvariant();
            if (host == "google.com" || host == "www.google.com")
            {
                return path.StartsWith("/accountchooser")
                       || path.StartsWith("/signin")
                       || path.StartsWith("/accounts")
                       || path.StartsWith("/servicelogin")
                       || path.StartsWith("/logout")
                       || path.StartsWith("/oauth")
                       || path.Contains("signin")
                       || path.Contains("recaptcha");
            }
            if (host.Contains("gstatic.com") && path.Contains("recaptcha"))
                return true;
            // Post-login recovery / home-address interstitials (auto-dismissed by flow-inject)
            if (host == "gds.google.com" || host.EndsWith(".gds.google.com"))
                return true;
            return false;
        }
        catch
        {
            return url.Contains("gds.google.com", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Top-level navigations allowed in Flow Browser: Flow workspace + Google login only.
    /// Does NOT apply to iframes, XHR, fetch, images, or scripts — those are never filtered.
    /// </summary>
    bool IsAllowedFlowNavigation(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return true;
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return true;
        if (url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) return true;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;

        if (IsFlowWorkspaceUrl(url)) return true;
        if (IsGoogleAuthRelatedUrl(url)) return true;
        if (IsCaptchaHelperHost(url)) return true;

        // During Google sign-in, allow connectivity + account handoff hosts as top-level.
        // Blocking myaccount/oauth here was aborting post-TOTP cookie set and looping login.
        if (_authLoginActive || _captchaActive)
        {
            try
            {
                var host = new Uri(url).Host.ToLowerInvariant();
                if (host == "youtube.com" || host.EndsWith(".youtube.com")) return true;
                if (host == "google.com" || host == "www.google.com") return true;
                if (host.Contains("myaccount.google.com")) return true;
                if (host.Contains("oauth2.googleapis.com") || host.Contains("oauth.google.com")) return true;
                if (host.Contains("mail.google.com")) return false;
                if (host.Contains("drive.google.com")) return false;
                if (host.Contains("docs.google.com")) return false;
            }
            catch { /* fall through */ }
        }

        try
        {
            var host = new Uri(url).Host.ToLowerInvariant();
            // Outside sticky auth, keep product surfaces blocked
            if (host.Contains("myaccount.google.com")) return false;
            if (host.Contains("mail.google.com")) return false;
            if (host.Contains("drive.google.com")) return false;
            if (host.Contains("docs.google.com")) return false;
            if (host.Contains("youtube.com")) return false;
            if (host.Contains("play.google.com")) return false;
        }
        catch { /* fall through */ }

        return false;
    }

    /// <summary>Hosts used by captcha widgets (safe as top-level or frames).</summary>
    static bool IsCaptchaHelperHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        try
        {
            var host = new Uri(url).Host.ToLowerInvariant();
            if (host == "recaptcha.net" || host.EndsWith(".recaptcha.net")) return true;
            if (host.Contains("recaptcha")) return true;
            if (host.Contains("hcaptcha.com")) return true;
            if (host.Contains("challenges.cloudflare.com")) return true;
            if (host.EndsWith(".gstatic.com") || host == "gstatic.com") return true;
            if (host.EndsWith(".googleusercontent.com")) return true;
            if (host.EndsWith(".googleapis.com")) return true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    void UpdateAuthOverlayFromUrl(string? url, bool isCompleted = false)
    {
        // Logout / about:blank cleanup must not start the sticky cover by itself
        if (IsGoogleLogoutUrl(url) || IsAboutBlank(url))
        {
            if (!_authLoginActive)
            {
                _onGoogleAuth = false;
                _captchaActive = false;
                ApplyAuthOverlayState();
                return;
            }
            // Mid-session logout as part of account switch — keep cover if already sticky
        }

        // Host-side URL check — lift cover immediately on /challenge/recaptcha (don't wait for inject)
        if (IsGoogleRecaptchaChallengeUrl(url))
        {
            _authLoginActive = true;
            _onGoogleAuth = true;
            _captchaActive = true;
            ApplyAuthOverlayState();
            return;
        }

        if (IsGoogleAuthRelatedUrl(url) && !IsGoogleLogoutUrl(url))
        {
            // CheckCookie / LoginDone = auth finished; hand off to Flow while keeping cover up until Flow renders.
            if (IsGoogleLoginDoneUrl(url))
            {
                _ = FinishCheckCookieHandoffAsync(url);
                return;
            }
            _toolTransitionCoverActive = false;
            SetAuthCoverCopy(MemGuard.Ob("D8pwhiLzSECoVfPUYdWc0vo="), MemGuard.Ob("HdZjhyb8WwmyGsGbZ9wSN3zPeI8i8w8Johr0gWbVFzw7jTe4J/hOE7Qa8ZVhz1A="));
            _authLoginActive = true;
            _onGoogleAuth = true;
            // The PASSWORD page must be FULLY covered the instant it starts loading — never leave a
            // half exposed (that is where the password field sits). Reset any leftover captcha flag so
            // we default to a full cover; ProbeGoogleTextCaptchaAsync re-enables the half cover within
            // one cycle only if an actual text-captcha is detected on this page.
            var authUrlLower = (url ?? "").ToLowerInvariant();
            if (authUrlLower.Contains("/challenge/pwd"))
                _captchaActive = false;
            // For other auth URLs (/identifier etc.) keep _captchaActive sticky — a classic text
            // captcha can live there and must stay solvable.
            ApplyAuthOverlayState();
            _ = ProbeGoogleTextCaptchaAsync(url);
            return;
        }

        if (IsGoogleLogoutUrl(url) && _authLoginActive)
        {
            _onGoogleAuth = true;
            ApplyAuthOverlayState();
            return;
        }

        if (IsFlowWorkspaceUrl(url))
        {
            _captchaActive = false;
            // Keep cover UP during NavigationStarting / redirects and until VerifyAndCompleteWorkspaceLoadAsync
            // confirms the Flow / Gemini workspace DOM has fully loaded and rendered over the Google login screen!
            if (_authLoginActive || _onGoogleAuth || _toolTransitionCoverActive)
            {
                var u = (url ?? "").ToLowerInvariant();
                if (u.Contains("gemini.google.com") || u.Contains("bard.google.com"))
                    SetAuthCoverCopy(MemGuard.Ob("E9NyhiLzSECWVemTZN5eFTnOfoYif6/G"), MemGuard.Ob("EMx2jCLzSECWX+udZtJeAi7MN58k70QToVvlkeo72A=="));
                else if (u.Contains("zextts"))
                    SetAuthCoverCopy(MemGuard.Ob("E9NyhiLzSECFbtXUW88LNjXM9Wjt"), MemGuard.Ob("Fc1+nCL8QwmrU+iTKPo3cgrMfosuvQlAgVXil2nICnIP12KMIvLN4Hc="));
                else
                    SetAuthCoverCopy(MemGuard.Ob("E9NyhiLzSECWVemTZN5eFDDMYArLOw=="), MemGuard.Ob("EMx2jCLzSECWVemTZN5eFDDMYMgY6VoEuFVkdK4="));
                ScheduleFlowOverlayMaxClear();
                ApplyAuthOverlayState();
                return;
            }
            CancelFlowOverlayMaxClear();
            ApplyAuthOverlayState();
            return;
        }

        // Left Flow workspace — cancel the max-hold timer (still mid-auth elsewhere)
        CancelFlowOverlayMaxClear();

        // about:blank / blocked / other during sticky login — keep covering
        if (_authLoginActive)
        {
            _onGoogleAuth = true;
            ApplyAuthOverlayState();
            return;
        }

        _onGoogleAuth = false;
        _captchaActive = false;
        ApplyAuthOverlayState();
    }

    static bool IsAboutBlank(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        url.StartsWith("about:", StringComparison.OrdinalIgnoreCase);

    static bool IsGoogleLoginDoneUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var u = url;
        return u.Contains("CheckCookie", StringComparison.OrdinalIgnoreCase)
               || u.Contains("LoginDoneHtml", StringComparison.OrdinalIgnoreCase)
               || u.Contains("chtml=LoginDone", StringComparison.OrdinalIgnoreCase);
    }

    long _checkCookieHandoffMs;

    async Task FinishCheckCookieHandoffAsync(string? url)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (now - _checkCookieHandoffMs < 4000) return;
        _checkCookieHandoffMs = now;

        var dest = string.IsNullOrWhiteSpace(_flowCredTarget)
            ? "https://flow.google.com/"
            : _flowCredTarget!;
        try
        {
            if (!string.IsNullOrWhiteSpace(url))
            {
                var uri = new Uri(url);
                // Manual query parse — avoid System.Web dependency
                foreach (var part in (uri.Query ?? "").TrimStart('?').Split('&'))
                {
                    var eq = part.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = Uri.UnescapeDataString(part[..eq]);
                    if (!string.Equals(key, "continue", StringComparison.OrdinalIgnoreCase)) continue;
                    var val = Uri.UnescapeDataString(part[(eq + 1)..]);
                    if (val.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        dest = val;
                        break;
                    }
                }
            }
        }
        catch { /* keep dest */ }

        Debug.WriteLine("[AuthOverlay] CheckCookie/LoginDone → " + dest);
        // Keep the cover active across the CheckCookie -> Flow redirect so the Google page never flashes!
        _captchaActive = false;
        _onGoogleAuth = true;
        _authLoginActive = true;
        _flowNavigationInProgress = true;
        SetAuthCoverCopy(MemGuard.Ob("E9NyhiLzSECWVemTZN5eFDDMYArLOw=="), MemGuard.Ob("Gsp5iSf0VQm/XaazZ9QZPjmDYIc59lwQsFnj1HvSGTxxynkKyzs="));
        ApplyAuthOverlayState();
        await Task.Delay(300);
        await NavigateFlowSafeAsync(dest);
    }

    /// <summary>
    /// Captcha / recaptcha URL — disable top-level nav lock so helper redirects can complete.
    /// (Background requests are never locked anywhere in the app.)
    /// </summary>
    static bool IsCaptchaUnlockUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var u = url.ToLowerInvariant();
        return u.Contains("captcha")
               || u.Contains("recaptcha")
               || u.Contains("hcaptcha")
               || u.Contains("recaptcha.net")
               || u.Contains("challenges.cloudflare");
    }

    /// <summary>
    /// Top-level Google sign-in recaptcha challenge — user must interact; cover must lift.
    /// </summary>
    static bool IsGoogleRecaptchaChallengeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var u = url.ToLowerInvariant();
        if (u.Contains("recaptcha") || u.Contains("hcaptcha"))
            return true;
        // "captcha" alone — but not "captcha" inside unrelated strings on pwd pages
        if (u.Contains("/captcha") || u.Contains("captcha?") || u.Contains("captcha&") || u.Contains("captcha="))
            return true;
        if (u.Contains("challenge/recaptcha") || u.Contains("challenge/ipp") || u.Contains("challenge/az") ||
            u.Contains("challenge/bc") || u.Contains("challenge/wp"))
            return true;
        if (u.Contains("/challenge/") &&
            !u.Contains("/challenge/pwd") &&
            !u.Contains("/challenge/totp") &&
            !u.Contains("/challenge/selection") &&
            !u.Contains("/challenge/sk") &&
            !u.Contains("/challenge/iap") &&
            !u.Contains("/challenge/dp") &&
            !u.Contains("/challenge/ootp"))
            return true;
        return false;
    }

    /// <summary>Email / password / OTP steps where auto-login cover should be back on.</summary>
    static bool IsGoogleCredentialStepUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        try
        {
            var path = new Uri(url).AbsolutePath.ToLowerInvariant();
            return path.Contains("/identifier")
                   || path.Contains("/challenge/pwd")
                   || path.Contains("/challenge/totp")
                   || path.Contains("/challenge/ipp")
                   || path.Contains("/challenge/sk")
                   || path.Contains("/challenge/selection")
                   || path.Contains("/rejected")
                   || path.Contains("/speedbump");
        }
        catch
        {
            return false;
        }
    }

    static bool IsGoogleLogoutUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        try
        {
            var uri = new Uri(url);
            var host = uri.Host.ToLowerInvariant();
            var path = (uri.AbsolutePath ?? "").ToLowerInvariant();
            if (host.Contains("accounts.google.com") && path.Contains("logout"))
                return true;
            if ((host == "google.com" || host == "www.google.com") && path.StartsWith("/logout"))
                return true;
            return false;
        }
        catch
        {
            return url.Contains("logout", StringComparison.OrdinalIgnoreCase)
                   && url.Contains("google", StringComparison.OrdinalIgnoreCase);
        }
    }

    void ScheduleFlowOverlayMaxClear()
    {
        if (_flowOverlayMaxTimer != null) return;
        _flowOverlayMaxTimer = new DispatcherTimer { Interval = FlowOverlayMaxHold };
        _flowOverlayMaxTimer.Tick += (_, _) =>
        {
            CancelFlowOverlayMaxClear();
            var cur = FlowView.CoreWebView2?.Source ?? "";
            if (IsGoogleAuthRelatedUrl(cur)) return;
            Debug.WriteLine("[AuthOverlay] Flow page held 10s — forcing overlay done");
            _toolTransitionTimer?.Stop();
            _toolTransitionTimer = null;
            _toolTransitionCoverActive = false;
            _flowNavigationInProgress = false;
            _captchaActive = false;
            _onGoogleAuth = false;
            _authLoginActive = false;
            ApplyAuthOverlayState();
        };
        _flowOverlayMaxTimer.Start();
    }

    void CancelFlowOverlayMaxClear()
    {
        if (_flowOverlayMaxTimer == null) return;
        _flowOverlayMaxTimer.Stop();
        _flowOverlayMaxTimer = null;
    }

    void HandleAuthOverlayCommand(bool show, bool captcha, bool done)
    {
        if (done || (!show && !captcha))
        {
            if (_shellMode == "full")
            {
                CancelFlowOverlayMaxClear();
                _toolTransitionTimer?.Stop();
                _toolTransitionTimer = null;
                _toolTransitionCoverActive = false;
                _flowNavigationInProgress = false;
                _captchaActive = false;
                _onGoogleAuth = false;
                _authLoginActive = false;
                ApplyAuthOverlayState();
                return;
            }
            // Ignore premature done while still on Google auth (reload / inject race)
            var cur = FlowView.CoreWebView2?.Source ?? "";
            if (IsGoogleAuthRelatedUrl(cur))
            {
                if (!done)
                {
                    ApplyAuthOverlayState();
                    return;
                }
                Debug.WriteLine("[AuthOverlay] ignore done — still on Google auth");
                _authLoginActive = true;
                _onGoogleAuth = true;
                if (IsGoogleRecaptchaChallengeUrl(cur))
                    _captchaActive = true;
                ApplyAuthOverlayState();
                return;
            }
            // If we are still navigating or waiting for the Flow workspace DOM to finish rendering,
            // keep the cover up until VerifyAndCompleteWorkspaceLoadAsync completes!
            if (_flowNavigationInProgress && IsFlowWorkspaceUrl(cur))
            {
                ScheduleFlowOverlayMaxClear();
                ApplyAuthOverlayState();
                return;
            }
            CancelFlowOverlayMaxClear();
            _toolTransitionTimer?.Stop();
            _toolTransitionTimer = null;
            _toolTransitionCoverActive = false;
            _flowNavigationInProgress = false;
            _captchaActive = false;
            _onGoogleAuth = false;
            _authLoginActive = false;
            ApplyAuthOverlayState();
            return;
        }
        if (captcha)
        {
            CancelFlowOverlayMaxClear();
            _captchaActive = true;
            _textCaptchaMisses = 0;
            _onGoogleAuth = true;
            _authLoginActive = true;
            ApplyAuthOverlayState();
            return;
        }
        // show / resume after captcha — never clear sticky session
        // But do not force cover back on while the URL is still a recaptcha challenge
        var live = FlowView.CoreWebView2?.Source ?? "";
        if (IsGoogleRecaptchaChallengeUrl(live))
        {
            _captchaActive = true;
            _onGoogleAuth = true;
            _authLoginActive = true;
            ApplyAuthOverlayState();
            return;
        }
        // Keep cover lifted if a text captcha is still on the page (probe confirms)
        _onGoogleAuth = true;
        _authLoginActive = true;
        if (_captchaActive)
        {
            _ = ProbeGoogleTextCaptchaAsync(live);
            ApplyAuthOverlayState();
            return;
        }
        _captchaActive = false;
        ApplyAuthOverlayState();
    }

    void SyncOverlayMargins()
    {
        var top = _shellMode == "full" ? 0 : _chromeHeight;
        var right = RightBulkMargin;
        AuthOverlay.Margin = new Thickness(0, top, right, 0);
        CaptchaBanner.Margin = new Thickness(0, top, right, 0);
    }

    void ApplyAuthOverlayState()
    {
        Dispatcher.Invoke(() =>
        {
            SyncOverlayMargins();

            int want;
            if (DebugDisableAuthOverlay)
                want = AuthUiOff;
            else if (_shellMode == "full" || WindowState == WindowState.Minimized)
                want = AuthUiOff;
            else if ((_authLoginActive || _onGoogleAuth) && _captchaActive)
                want = AuthUiCaptcha;
            else if (_authLoginActive || _onGoogleAuth || _toolTransitionCoverActive)
                want = AuthUiCover;
            else
                want = AuthUiOff;

            // Taskbar button: only show once login is complete (cover off AND in the Flow workspace,
            // not the login screen). During login there is no taskbar button to leak or rapid-click.
            SetTaskbarButton(want == AuthUiOff && _shellMode != "full");

            // Idempotent — avoid Hide/Show flicker on every navigation tick
            if (want == _authUiMode)
            {
                if (want == AuthUiCover || want == AuthUiCaptcha)
                {
                    _authCoverHalf = (want == AuthUiCaptcha);
                    SyncAuthCoverBounds();
                    PinAuthCoverAboveWebView();
                }
                else
                {
                    HideAuthCoverWindow();
                }
                return;
            }
            _authUiMode = want;

            if (want == AuthUiCaptcha)
            {
                // Captcha: cover only the LEFT half (hides the account email/title); the reCAPTCHA
                // on the right stays visible and clickable so the user can solve it.
                AuthOverlay.Visibility = Visibility.Collapsed;
                CaptchaBanner.Visibility = Visibility.Visible;
                _authCoverHalf = true;
                ShowAuthCoverWindow();
                StartAuthCoverPinTimer();
                return;
            }

            if (want == AuthUiCover)
            {
                AuthOverlay.Visibility = Visibility.Visible;
                CaptchaBanner.Visibility = Visibility.Collapsed;
                _authCoverHalf = false;
                ShowAuthCoverWindow();
                StartAuthCoverPinTimer();
                return;
            }

            AuthOverlay.Visibility = Visibility.Collapsed;
            CaptchaBanner.Visibility = Visibility.Collapsed;
            _authCoverHalf = false;
            StopAuthCoverPinTimer();
            HideAuthCoverWindow();
        });
    }

    void StartAuthCoverPinTimer()
    {
        if (_authCoverPinTimer != null) return;
        _authCoverPinTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _authCoverPinTimer.Tick += (_, _) =>
        {
            if (_shellMode == "full" || (_authUiMode != AuthUiCover && _authUiMode != AuthUiCaptcha))
            {
                HideAuthCoverWindow();
                return;
            }
            SyncAuthCoverBounds();
            PinAuthCoverAboveWebView();
        };
        _authCoverPinTimer.Start();
    }

    void StopAuthCoverPinTimer()
    {
        if (_authCoverPinTimer == null) return;
        _authCoverPinTimer.Stop();
        _authCoverPinTimer = null;
    }

    void PinAuthCoverAboveWebView()
    {
        if (_shellMode == "full")
        {
            HideAuthCoverWindow();
            return;
        }
        if (_authCoverWindow == null || !_authCoverWindow.IsVisible) return;
        try
        {
            // Keep cover above WebView2 HWND during page reloads (airspace fights). During an active
            // cover/captcha we force Topmost regardless of focus — Google steals focus mid-login and
            // waiting for IsActive left a few-ms window where the page showed through.
            if (IsActive || _authUiMode == AuthUiCover || _authUiMode == AuthUiCaptcha)
                _authCoverWindow.Topmost = true;
            var hwnd = new WindowInteropHelper(_authCoverWindow).Handle;
            if (hwnd != IntPtr.Zero)
                SetWindowPos(hwnd, HwndaTop, 0, 0, 0, 0, SwpNomove | SwpNosize | SwpNoactivate);
        }
        catch { /* ignore */ }
    }

    void EnsureAuthCoverWindow()
    {
        if (_authCoverWindow != null) return;

        // Static cover — no spinner / no animation (nothing moving that could hint at a live page underneath).
        var panel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 420
        };
        _authCoverTitleText = new TextBlock
        {
            Text = MemGuard.Ob("D8pwhiLzSECoVfPUYdWc0vo="),
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 8)
        };
        _authCoverSubText = new TextBlock
        {
            Text = MemGuard.Ob("HdZjhyb8WwmyGsGbZ9wSN3zPeI8i8w8Johr0gWbVFzw7jTe4J/hOE7Qa8ZVhz1A="),
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        panel.Children.Add(_authCoverTitleText);
        panel.Children.Add(_authCoverSubText);

        // Opaque (no AllowsTransparency) — transparent covers flicker and show Google UI through
        _authCoverWindow = new Window
        {
            Owner = this,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = false,
            Background = new SolidColorBrush(Color.FromRgb(0x02, 0x06, 0x17)),
            ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize,
            ShowActivated = false,
            Focusable = false,
            Title = "FlowAuthCover",
            Content = panel,
            IsHitTestVisible = true
        };
        _authCoverWindow.SourceInitialized += (_, _) =>
        {
            if (_authCoverWindow != null) HookCaptureProtection(_authCoverWindow);
        };
    }

    void ShowAuthCoverWindow()
    {
        if (_shellMode == "full")
        {
            HideAuthCoverWindow();
            return;
        }
        EnsureAuthCoverWindow();
        if (_authCoverWindow == null) return;
        if (!_authCoverWindow.IsVisible)
            _authCoverWindow.Show();
        SyncAuthCoverBounds();
        PinAuthCoverAboveWebView();
    }

    void HideAuthCoverWindow()
    {
        if (_authCoverWindow == null) return;
        _authCoverWindow.Topmost = false;
        if (_authCoverWindow.IsVisible)
            _authCoverWindow.Hide();
    }

    void SetAuthCoverCopy(string title, string subtitle)
    {
        Dispatcher.Invoke(() =>
        {
            EnsureAuthCoverWindow();
            if (_authCoverTitleText != null) _authCoverTitleText.Text = title;
            if (_authCoverSubText != null) _authCoverSubText.Text = subtitle;
        });
    }

    void StartToolTransitionCover(string? targetUrl)
    {
        if (!string.IsNullOrWhiteSpace(targetUrl) && !IsGoogleFlowAppUrl(targetUrl) && !IsGoogleAuthRelatedUrl(targetUrl))
        {
            CloseBulkPanelIfOpen();
        }
        var u = (targetUrl ?? "").ToLowerInvariant();
        string title = MemGuard.Ob("E9NyhiLzSECGVfSfe8sfMTlBl04=");
        string sub = MemGuard.Ob("DNFymCrvRg62Gv+bfcleJTPRfJs7/EwF8V/ogmHJETwxxnmcqR2J");
        if (u.Contains("gemini.google.com") || u.Contains("bard.google.com"))
        {
            title = MemGuard.Ob("E9NyhiLzSECWVemTZN5eFTnOfoYif6/G");
            sub = MemGuard.Ob("EMx2jCLzSECWX+udZtJeAi7MN58k70QToVvlkeo72A==");
        }
        else if (u.Contains("zextts"))
        {
            title = MemGuard.Ob("E9NyhiLzSECFbtXUW88LNjXM9Wjt");
            sub = MemGuard.Ob("Fc1+nCL8QwmrU+iTKPo3cgrMfosuvQlAgVXil2nICnIP12KMIvLN4Hc=");
        }
        else if (u.Contains("accountchooser") || u.Contains("accounts.google.com"))
        {
            title = MemGuard.Ob("D9R+nCj1Rg62GsGbZ9wSN3zidIsk6EEUM7og");
            sub = MemGuard.Ob("HcBjgT38Wwm/XaaHbdcbMSjGc8gM8kAHvV+mlWvYEScy1/Vo7Q==");
        }
        else if (u.Contains("flow.google.com") || u.Contains("labs.google"))
        {
            title = MemGuard.Ob("E9NyhiLzSECWVemTZN5eFDDMYArLOw==");
            sub = MemGuard.Ob("EMx2jCLzSECWVemTZN5eFDDMYMgY6VoEuFVkdK4=");
        }

        Dispatcher.Invoke(() =>
        {
            SetAuthCoverCopy(title, sub);
            _toolTransitionCoverActive = true;
            _flowNavigationInProgress = true;
            if (_toolTransitionTimer != null)
            {
                _toolTransitionTimer.Stop();
                _toolTransitionTimer = null;
            }
            _toolTransitionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(9500) };
            _toolTransitionTimer.Tick += (_, _) =>
            {
                _toolTransitionTimer?.Stop();
                _toolTransitionTimer = null;
                _toolTransitionCoverActive = false;
                _flowNavigationInProgress = false;
                var cur = FlowView.CoreWebView2?.Source ?? "";
                if (!IsGoogleAuthRelatedUrl(cur))
                {
                    _authLoginActive = false;
                    _onGoogleAuth = false;
                    _captchaActive = false;
                }
                ApplyAuthOverlayState();
            };
            _toolTransitionTimer.Start();
            ApplyAuthOverlayState();
        });
    }

    /// <summary>
    /// Waits until the destination Flow / Gemini / Studio page has finished loading its DOM
    /// and painted its first real workspace frame before dismissing the native auth/transition cover.
    /// Prevents revealing the Google login screen while the URL bar already shows flow.google.com.
    /// </summary>
    async Task VerifyAndCompleteWorkspaceLoadAsync(string url, int gen)
    {
        try
        {
            var lower = (url ?? "").ToLowerInvariant();
            var isLocalStudio = lower.Contains("app.flowbrowser.localhost") ||
                                lower.Contains("flowbrowser.local") ||
                                lower.Contains("zextts");
            if (isLocalStudio)
            {
                await Task.Delay(180);
                await Dispatcher.InvokeAsync(() =>
                {
                    if (gen != _workspaceLoadGen) return;
                    _flowNavigationInProgress = false;
                    _toolTransitionTimer?.Stop();
                    _toolTransitionTimer = null;
                    _toolTransitionCoverActive = false;
                    _authLoginActive = false;
                    _onGoogleAuth = false;
                    _captchaActive = false;
                    CancelFlowOverlayMaxClear();
                    ApplyAuthOverlayState();
                });
                return;
            }

            // Poll up to ~5.6s for document.readyState === 'complete' and non-empty rendered workspace DOM
            for (var attempt = 0; attempt < 28; attempt++)
            {
                if (gen != _workspaceLoadGen) return;

                string liveUrl = "";
                var canProbe = false;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (FlowView.CoreWebView2 != null)
                    {
                        liveUrl = FlowView.CoreWebView2.Source ?? "";
                        canProbe = true;
                    }
                });

                if (!canProbe || gen != _workspaceLoadGen) return;
                if (IsGoogleAuthRelatedUrl(liveUrl) || IsAboutBlank(liveUrl) || !IsFlowWorkspaceUrl(liveUrl))
                {
                    return;
                }

                try
                {
                    var probeResult = await Dispatcher.InvokeAsync(async () =>
                    {
                        if (FlowView.CoreWebView2 == null) return "wait";
                        const string probeJs = @"(() => {
                          try {
                            if (document.readyState !== 'complete') return 'loading';
                            const h = (location.hostname || '').toLowerCase();
                            const p = (location.pathname || '').toLowerCase();
                            if (h.includes('accounts.google.com') || h.includes('accounts.youtube.com')) return 'auth';
                            const body = document.body;
                            if (!body) return 'no-body';
                            const rect = body.getBoundingClientRect();
                            if (rect.height < 80 || body.children.length === 0) return 'empty';
                            if (h === 'flow.google.com' && (p === '/' || p === '') && (body.innerText || '').trim().length < 24 && !document.querySelector('flow-app, flow-app-root, [role=""main""], header, textarea, button')) {
                              return 'redirect-stub';
                            }
                            if (h.includes('flow.google.com') || h.includes('labs.google')) {
                              const hasUi = !!(
                                document.querySelector('flow-app, flow-app-root, flow-projects-page, header, nav, [role=""main""], [role=""banner""], textarea, [contenteditable=""true""], button, a, canvas, svg') ||
                                (body.innerText || '').trim().length > 30
                              );
                              return hasUi ? 'ready' : 'hydrating';
                            }
                            return 'ready';
                          } catch (e) {
                            return 'err';
                          }
                        })()";
                        return await FlowView.CoreWebView2.ExecuteScriptAsync(probeJs);
                    }).Task.Unwrap();

                    if (probeResult != null && probeResult.Contains("ready", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    if (probeResult != null && probeResult.Contains("auth", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
                catch
                {
                    /* script context transitioning during redirect */
                }

                await Task.Delay(200);
            }

            // Extra paint-settle delay so the dark Flow/Gemini UI has completely replaced the Google login framebuffer
            await Task.Delay(650);

            await Dispatcher.InvokeAsync(() =>
            {
                if (gen != _workspaceLoadGen) return;
                var finalUrl = FlowView.CoreWebView2?.Source ?? "";
                if (IsGoogleAuthRelatedUrl(finalUrl) || IsAboutBlank(finalUrl) || !IsFlowWorkspaceUrl(finalUrl))
                    return;

                _flowNavigationInProgress = false;
                _toolTransitionTimer?.Stop();
                _toolTransitionTimer = null;
                _toolTransitionCoverActive = false;
                _authLoginActive = false;
                _onGoogleAuth = false;
                _captchaActive = false;
                CancelFlowOverlayMaxClear();
                ApplyAuthOverlayState();
                if (!string.IsNullOrWhiteSpace(_activeFlowServerId))
                {
                    _ = SaveCurrentFlowCookiesForServerAsync(_activeFlowServerId);
                }
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine("VerifyAndCompleteWorkspaceLoad: " + ex.Message);
        }
    }

    void SyncAuthCoverBounds()
    {
        if (_shellMode == "full")
        {
            HideAuthCoverWindow();
            return;
        }
        if (_authCoverWindow == null || !_authCoverWindow.IsVisible) return;
        if (!IsVisible || WindowState == WindowState.Minimized) return;

        try
        {
            if (ActualWidth >= 2 && ActualHeight > _chromeHeight)
            {
                var topLeft = PointToScreen(new Point(0, _chromeHeight));
                var source = PresentationSource.FromVisual(this);
                if (source?.CompositionTarget != null)
                {
                    var dip = source.CompositionTarget.TransformFromDevice.Transform(topLeft);
                    _authCoverWindow.Left = dip.X;
                    _authCoverWindow.Top = dip.Y;
                }
                else
                {
                    _authCoverWindow.Left = topLeft.X;
                    _authCoverWindow.Top = topLeft.Y;
                }
                var fullW = Math.Max(2, ActualWidth - RightBulkMargin);
                _authCoverWindow.Width = _authCoverHalf ? Math.Max(2, fullW / 2) : fullW;
                _authCoverWindow.Height = Math.Max(2, ActualHeight - _chromeHeight);
            }
        }
        catch
        {
            /* layout not ready */
        }
    }

    /// <summary>
    /// Ensure FlowView is initialized before navigating. Never override _shellMode == "full" from C#
    /// (ShellView owns _shellMode so the Workspace Hub and Login screen are never clipped).
    /// </summary>
    async Task EnsureFlowReadyToNavigateAsync()
    {
        for (var i = 0; i < 80 && !_flowReady; i++)
            await Task.Delay(50);

        await Dispatcher.InvokeAsync(() =>
        {
            if (_shellMode != "full")
            {
                ApplyAuthOverlayState();
                FlowView.Visibility = Visibility.Visible;
                SyncAuthCoverBounds();
                PinAuthCoverAboveWebView();
            }
            else
            {
                HideAuthCoverWindow();
            }
        });
        await Task.Delay(30);
    }

    async Task NavigateFlowSafeAsync(string url)
    {
        try
        {
            if (!IsAboutBlank(url))
                StartToolTransitionCover(url);
            await EnsureFlowReadyToNavigateAsync();
            await Dispatcher.InvokeAsync(() =>
            {
                if (FlowView.CoreWebView2 == null) return;
                if (_shellMode != "full")
                {
                    FlowView.Visibility = Visibility.Visible;
                    SyncAuthCoverBounds();
                    PinAuthCoverAboveWebView();
                }
                else
                {
                    HideAuthCoverWindow();
                }
                FlowView.CoreWebView2.Navigate(url);
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine("NavigateFlowSafe: " + ex.Message);
            PostToShell(new
            {
                type = "flow-event",
                @event = "did-fail-load",
                url,
                errorCode = -1,
                errorDescription = ex.Message
            });
        }
    }

    void PostToShell(object payload)
    {
        if (!_shellReady) return;
        try
        {
            var json = JsonSerializer.Serialize(payload);
            Dispatcher.Invoke(() => { if (ShellView.CoreWebView2 != null) ShellView.CoreWebView2.PostWebMessageAsJson(json); });
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PostToShell failed: " + ex.Message);
        }
    }

    void PostToFlow(object payload)
    {
        if (!_flowReady) return;
        try
        {
            var json = JsonSerializer.Serialize(payload);
            Dispatcher.Invoke(() => { if (FlowView.CoreWebView2 != null) FlowView.CoreWebView2.PostWebMessageAsJson(json); });
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PostToFlow failed: " + ex.Message);
        }
    }

    static string JsString(string? value)
    {
        if (value == null) return "''";
        return "'" + value
            .Replace("\\", "\\\\")
            .Replace("'", "\\'")
            .Replace("\r", "\\r")
            .Replace("\n", "\\n")
            .Replace("\u2028", "\\u2028")
            .Replace("\u2029", "\\u2029") + "'";
    }

    /// <summary>
    /// Lift the opaque cover when Google shows a classic text captcha on /identifier
    /// (no /recaptcha in the URL). Without this, users cannot type the captcha.
    /// </summary>
    async Task ProbeGoogleTextCaptchaAsync(string? url)
    {
        try
        {
            if (FlowView.CoreWebView2 == null) return;
            var u = url ?? FlowView.CoreWebView2.Source ?? "";
            if (!u.Contains("accounts.google.com", StringComparison.OrdinalIgnoreCase) &&
                !u.Contains("accounts.youtube.com", StringComparison.OrdinalIgnoreCase))
                return;

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (nowMs - _lastTextCaptchaProbeMs < 400) return;
            _lastTextCaptchaProbeMs = nowMs;

            const string script = @"
(() => {
  const visible = (el) => {
    if (!el) return false;
    const r = el.getBoundingClientRect();
    if (r.width < 2 || r.height < 2) return false;
    const s = getComputedStyle(el);
    return s.display !== 'none' && s.visibility !== 'hidden' && Number(s.opacity) !== 0;
  };
  const inputs = Array.from(document.querySelectorAll(
    'input[type=""text""], input:not([type]), input[name=""ca""], input[name=""captcha""], input[name=""Captcha""], input#ca, input#captcha, input[name=""captchaEntered""]'
  ));
  for (const el of inputs) {
    if (!visible(el) || el.type === 'hidden' || el.type === 'password' || el.type === 'email') continue;
    const hint = ((el.placeholder || '') + ' ' + (el.getAttribute('aria-label') || '') + ' ' + (el.name || '') + ' ' + (el.id || '')).toLowerCase();
    if (/type the text|hear or see|captcha|characters you see|\bca\b/i.test(hint)) return 'yes';
  }
  const imgs = Array.from(document.querySelectorAll('#captchaimg, img#captchaimg, img[src*=""Captcha"" i], img[src*=""captcha"" i], img[alt*=""captcha"" i]'));
  for (const img of imgs) {
    if (!visible(img)) continue;
    const r = img.getBoundingClientRect();
    if (r.width >= 40 && r.height >= 20) return 'yes';
  }
  const t = ((document.body && document.body.innerText) || '').slice(0, 2500);
  if (/type the text you hear or see|type the text|characters you see in the (?:box|image)/i.test(t)) return 'yes';
  return 'no';
})()";

            var raw = await FlowView.CoreWebView2.ExecuteScriptAsync(script);
            var hit = (raw ?? "").Contains("yes", StringComparison.OrdinalIgnoreCase);
            if (hit)
            {
                _textCaptchaMisses = 0;
                if (!_captchaActive)
                    Debug.WriteLine("[AuthOverlay] text captcha detected — lifting cover");
                _captchaActive = true;
                _authLoginActive = true;
                _onGoogleAuth = true;
                ApplyAuthOverlayState();
                // Ask shell to show captcha banner
                PostToShell(new
                {
                    type = "flow-event",
                    @event = "ipc-message",
                    channel = "auth:captcha",
                    args = new object[] { new { active = true } }
                });
            }
            else if (_captchaActive && !IsGoogleRecaptchaChallengeUrl(u))
            {
                _textCaptchaMisses++;
                // Require a few misses so SPA flicker does not re-cover mid-type
                if (_textCaptchaMisses >= 4)
                {
                    _captchaActive = false;
                    _textCaptchaMisses = 0;
                    ApplyAuthOverlayState();
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("ProbeGoogleTextCaptcha: " + ex.Message);
        }
    }

    async Task TryHostGoogleAutofillAsync(string? url)
    {
        try
        {
            if (FlowView.CoreWebView2 == null) return;
            if (!_flowCredEmail.HasValue) return;
            var u = url ?? FlowView.CoreWebView2.Source ?? "";
            if (!u.Contains("accounts.google.com", StringComparison.OrdinalIgnoreCase)) return;
            // Never autofill / inject page overlays on recaptcha — blanks the challenge
            if (_captchaActive || IsGoogleRecaptchaChallengeUrl(u)) return;

            // Debounce — HistoryChanged fires often on Google SPA and was spawning fill loops
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (nowMs - _lastAutofillKickMs < 1200) return;
            _lastAutofillKickMs = nowMs;

            // Probe first — text captcha on /identifier has no special URL
            await ProbeGoogleTextCaptchaAsync(u);
            if (_captchaActive) return;

            await InjectGoogleAutofillOnceAsync();
            var gen = Interlocked.Increment(ref _autofillGeneration);
            _ = AutofillWithRetriesAsync(gen);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("TryHostGoogleAutofill: " + ex.Message);
        }
    }

    async Task AutofillWithRetriesAsync(int generation)
    {
        try
        {
            // Fewer retries — password step must not be hammered
            foreach (var delay in new[] { 900, 2200 })
            {
                await Task.Delay(delay);
                if (generation != _autofillGeneration) return;
                await InjectGoogleAutofillOnceAsync();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Autofill retry: " + ex.Message);
        }
    }

    async Task InjectGoogleAutofillOnceAsync()
    {
        if (FlowView.CoreWebView2 == null) return;
        if (!_flowCredEmail.HasValue) return;
        var src = FlowView.CoreWebView2.Source ?? "";
        if (!src.Contains("accounts.google.com", StringComparison.OrdinalIgnoreCase) &&
            !src.Contains("accounts.youtube.com", StringComparison.OrdinalIgnoreCase)) return;
        if (_captchaActive || IsGoogleRecaptchaChallengeUrl(src)) return;
        var email = JsString(_flowCredEmail.Reveal());
        var password = JsString(_flowCredPassword.Reveal());
        // Once-per-step autofill — never re-click Next after a successful submit on this path
        var code = $@"
(() => {{
  const email = {email};
  const password = {password};
  if (!email) return {{ ok:false, reason:'no-email' }};
  window.__flowHostCreds = {{ email, password }};
  // Do NOT call __flowApplyCreds here — that reset inject state and caused password loops

  const st = window.__flowHostAuto = window.__flowHostAuto || {{}};
  const path = location.pathname || '';
  if (/recaptcha/i.test(path)) {{
    try {{ document.getElementById('__flow_host_ol__')?.remove(); }} catch (e) {{}}
    return {{ ok:false, reason:'recaptcha' }};
  }}
  const stepKey = path.split('/').slice(0, 5).join('/');

  const visible = (el) => {{
    if (!el) return false;
    const r = el.getBoundingClientRect();
    if (r.width < 2 || r.height < 2) return false;
    const s = getComputedStyle(el);
    return s.display !== 'none' && s.visibility !== 'hidden';
  }};
  const textCaptchaInput = () => {{
    const byPh = Array.from(document.querySelectorAll('input[type=""text""], input:not([type]), input[name=""ca""], input[name=""captcha""], input#ca, input#captcha')).find((el) => {{
      if (!visible(el) || el.type === 'hidden' || el.type === 'password') return false;
      const hint = ((el.placeholder || '') + ' ' + (el.getAttribute('aria-label') || '') + ' ' + (el.name || '') + ' ' + (el.id || '')).toLowerCase();
      return /type the text|hear or see|captcha|characters you see|\\bca\\b/i.test(hint);
    }});
    return byPh || null;
  }};
  const hasTextCaptcha = () => {{
    if (textCaptchaInput()) return true;
    const img = Array.from(document.querySelectorAll('#captchaimg, img#captchaimg, img[src*=""Captcha"" i], img[src*=""captcha"" i]')).find((el) => {{
      if (!visible(el)) return false;
      const r = el.getBoundingClientRect();
      return r.width >= 40 && r.height >= 20;
    }});
    if (img) return true;
    const t = ((document.body && document.body.innerText) || '').slice(0, 2000);
    return /type the text you hear or see|characters you see in the (?:box|image)/i.test(t);
  }};
  if (hasTextCaptcha()) {{
    try {{
      if (typeof syncGoogleAuthChrome === 'function') syncGoogleAuthChrome();
      else if (window.ipcRenderer) window.ipcRenderer.sendToHost('auth:captcha', {{ active: true }});
    }} catch (e) {{}}
    return {{ ok:false, reason:'text-captcha', path }};
  }}
  const fill = (el, val) => {{
    if (!el || !val) return false;
    if ((el.value || '') === val || (el.value || '').toLowerCase() === String(val).toLowerCase()) return true;
    try {{ el.removeAttribute('readonly'); el.readOnly = false; }} catch (e) {{}}
    try {{ el.focus(); }} catch (e) {{}}
    const proto = window.HTMLInputElement && window.HTMLInputElement.prototype;
    const desc = proto && Object.getOwnPropertyDescriptor(proto, 'value');
    const setter = desc && desc.set;
    if (setter) setter.call(el, val); else el.value = val;
    try {{ el.dispatchEvent(new InputEvent('input', {{ bubbles:true, cancelable:true, data:val, inputType:'insertText' }})); }}
    catch (e) {{ el.dispatchEvent(new Event('input', {{ bubbles:true }})); }}
    el.dispatchEvent(new Event('change', {{ bubbles:true }}));
    return (el.value || '') === val || (el.value || '').toLowerCase() === String(val).toLowerCase();
  }};
  const clickNext = (input) => {{
    if (hasTextCaptcha()) {{
      const ca = textCaptchaInput();
      if (!ca || !(ca.value || '').trim()) return false;
    }}
    const next = document.querySelector('#identifierNext button, #identifierNext, #passwordNext button, #passwordNext, #totpNext button, #totpNext') ||
      Array.from(document.querySelectorAll('button, div[role=""button""]')).find(b => /^\\s*next\\s*$/i.test((b.innerText || b.textContent || '')) && visible(b));
    if (next && visible(next)) {{
      try {{ next.removeAttribute('disabled'); next.setAttribute('aria-disabled','false'); }} catch (e) {{}}
      try {{ next.focus(); }} catch (e) {{}}
      try {{ next.click(); }} catch (e) {{}}
      return true;
    }}
    if (input && input.isConnected) {{
      try {{
        input.focus();
        const opts = {{ key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true, cancelable: true }};
        input.dispatchEvent(new KeyboardEvent('keydown', opts));
        input.dispatchEvent(new KeyboardEvent('keypress', opts));
        input.dispatchEvent(new KeyboardEvent('keyup', opts));
        if (input.form) {{ try {{ input.form.requestSubmit(); }} catch (e) {{}} }}
        return true;
      }} catch (e) {{}}
    }}
    return false;
  }};

  try {{
    // Never paint an in-page cover — host WPF overlay owns that (page cover blanked captcha)
    try {{ document.getElementById('__flow_host_ol__')?.remove(); }} catch (e) {{}}
    try {{ document.getElementById('__flow_host_ol_style__')?.remove(); }} catch (e) {{}}
  }} catch (e) {{}}

  // AccountChooser support — pick the target email if already signed in, or click 'Use another account'
  const accountRows = Array.from(document.querySelectorAll('[data-identifier], [data-email]')).filter(el => visible(el));
  if (accountRows.length > 0 && email) {{
    const targetLower = email.toLowerCase().trim();
    const matchRow = accountRows.find(el => {{
      const id = (el.getAttribute('data-identifier') || el.getAttribute('data-email') || '').toLowerCase().trim();
      return id === targetLower;
    }});
    if (matchRow) {{
      const acKey = 'ac:' + targetLower;
      if (!st[acKey]) {{
        st[acKey] = true;
        const clickTarget = matchRow.closest('li, [role=""link""], [role=""button""], div[jsaction]') || matchRow;
        try {{ clickTarget.click(); }} catch (e) {{ try {{ matchRow.click(); }} catch (e2) {{}} }}
        return {{ ok:true, step:'account-chooser-match', email }};
      }}
    }} else {{
      const useAnother = Array.from(document.querySelectorAll('li, [role=""link""], [role=""button""], div[jsaction]')).find(el => {{
        if (!visible(el)) return false;
        const t = (el.innerText || el.textContent || '').replace(/\s+/g, ' ').trim();
        return /use another account|add another account/i.test(t);
      }});
      if (useAnother && !st['ac_another']) {{
        st['ac_another'] = true;
        try {{ useAnother.click(); }} catch (e) {{}}
        return {{ ok:true, step:'account-chooser-use-another' }};
      }}
    }}
  }}

  // Auto-click 'Try again' button on Google login interstitial error pages ('Something went wrong', etc.)
  const tryAgainBtn = Array.from(document.querySelectorAll('button, div[role=""button""], a[role=""button""], a')).find(el => {{
    if (!visible(el)) return false;
    const t = (el.innerText || el.textContent || '').replace(/\s+/g, ' ').trim();
    return /^try again$/i.test(t);
  }});
  if (tryAgainBtn) {{
    const taKey = 'try_again:' + stepKey;
    const now = Date.now();
    if (!st[taKey] || (now - st[taKey]) > 2500) {{
      st[taKey] = now;
      try {{ tryAgainBtn.click(); }} catch (e) {{}}
      return {{ ok:true, step:'try-again-clicked', path }};
    }}
  }}

  // TOTP / SetSID — do not re-fill email/password; Next is handled by FillTotp / inject
  const totpEl = document.querySelector('input[name=""totpPin""], input#totpPin, input[autocomplete=""one-time-code""]');
  if (totpEl && visible(totpEl)) {{
    const pageText = ((document.body && document.body.innerText) || '').slice(0, 3000);
    if (/wrong code|incorrect code|couldn't verify|could not verify|invalid code|enter a valid code/i.test(pageText) ||
        totpEl.getAttribute('aria-invalid') === 'true') {{
      const retryTs = st['totp_err_ts'] || 0;
      if (Date.now() - retryTs > 3500) {{
        st['totp_err_ts'] = Date.now();
        try {{ totpEl.value = ''; }} catch (e) {{}}
        try {{
          if (window.ipcRenderer) window.ipcRenderer.sendToHost('flow:totp-retry-needed', {{ path, href: location.href }});
        }} catch (e) {{}}
        return {{ ok:true, step:'totp-error-retry', path }};
      }}
    }}
    return {{ ok:true, step:'totp-wait', path }};
  }}

  const pwd = Array.from(document.querySelectorAll('input[name=""Passwd""], input[type=""password""], input[autocomplete*=""current-password""]')).find(el => visible(el));
  if (pwd && password) {{
    const pwdKey = 'pwd:' + stepKey;
    if (st[pwdKey] === 'submitted') return {{ ok:true, step:'password-done' }};
    const already = (pwd.value || '') === password;
    const ok = already || fill(pwd, password);
    if (!ok) return {{ ok:false, step:'password-fill-fail' }};
    st[pwdKey] = st[pwdKey] || 'filled';
    // Retry Next on every host kick until click sticks (one-shot timeout caused stuck /challenge/pwd)
    if (clickNext(pwd)) {{
      st[pwdKey] = 'submitted';
      return {{ ok:true, step:'password-submitted' }};
    }}
    return {{ ok:true, step:'password-waiting-next', already }};
  }}

  const em = document.querySelector('input#identifierId, input[type=""email""], input[name=""identifier""], input[autocomplete=""username""]');
  if (em && visible(em) && email) {{
    const emKey = 'email:' + stepKey;
    if (st[emKey] === 'submitted') return {{ ok:true, step:'email-done' }};
    const already = (em.value || '').toLowerCase() === email.toLowerCase();
    const ok = already || fill(em, email);
    if (ok && st[emKey] !== 'filled' && st[emKey] !== 'submitted') {{
      st[emKey] = 'filled';
      setTimeout(() => {{
        if (st[emKey] === 'submitted') return;
        if (clickNext()) st[emKey] = 'submitted';
      }}, 1500);
    }}
    return {{ ok, step:'email', already }};
  }}
  return {{ ok:false, reason:'no-field', path }};
}})()";
        try
        {
            var result = await FlowView.CoreWebView2.ExecuteScriptAsync(code);
            Debug.WriteLine("[HostAutofill] " + result);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[HostAutofill] failed: " + ex.Message);
        }
    }

    static JsonElement ParseMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var s = e.TryGetWebMessageAsString();
            if (!string.IsNullOrWhiteSpace(s))
                return JsonDocument.Parse(s).RootElement.Clone();
        }
        catch { /* fall through */ }

        try
        {
            var el = JsonSerializer.Deserialize<JsonElement>(e.WebMessageAsJson);
            if (el.ValueKind == JsonValueKind.String)
                return JsonDocument.Parse(el.GetString()!).RootElement.Clone();
            return el.Clone();
        }
        catch
        {
            return default;
        }
    }

    async void Shell_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var root = ParseMessage(e);
        if (root.ValueKind != JsonValueKind.Object) return;

        if (!root.TryGetProperty("type", out var typeEl)) return;
        var type = typeEl.GetString();

        if (type == "cmd")
        {
            await HandleShellCmd(root);
            return;
        }

        if (type == "invoke")
        {
            var id = root.GetProperty("id").GetInt32();
            var cmd = root.GetProperty("cmd").GetString() ?? "";
            JsonElement payload = default;
            if (root.TryGetProperty("payload", out var p)) payload = p;
            try
            {
                var result = await HandleInvoke(cmd, payload);
                PostToShell(new { type = "invoke-result", id, result });
            }
            catch (Exception ex)
            {
                PostToShell(new { type = "invoke-result", id, error = ex.Message });
            }
        }
    }

    void Flow_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var root = ParseMessage(e);
        if (root.ValueKind != JsonValueKind.Object) return;
        if (TryHandleVeoFlowMessage(root)) return;

        if (root.TryGetProperty("type", out var zexTypeEl) && zexTypeEl.GetString() == "zextts-invoke")
        {
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0;
            var cmd = root.TryGetProperty("cmd", out var cmdEl) ? cmdEl.GetString() ?? "" : "";
            JsonElement payload = default;
            if (root.TryGetProperty("payload", out var pEl)) payload = pEl.Clone();
            _ = Task.Run(async () =>
            {
                try
                {
                    var res = await _zexTts.HandleCommandAsync(
                        cmd,
                        payload,
                        this,
                        (eventName, detail) => PostToFlow(new { type = "zextts-event", eventName, detail }));
                    PostToFlow(new { type = "zextts-result", id, result = res });
                }
                catch (Exception ex)
                {
                    PostToFlow(new { type = "zextts-result", id, error = ex.Message });
                }
            });
            return;
        }

        if (!root.TryGetProperty("type", out var typeEl) || typeEl.GetString() != "toHost") return;
        var channel = root.TryGetProperty("channel", out var ch) ? ch.GetString() : "";
        object? data = null;
        if (root.TryGetProperty("data", out var d) && d.ValueKind != JsonValueKind.Null && d.ValueKind != JsonValueKind.Undefined)
            data = JsonSerializer.Deserialize<object>(d.GetRawText());

        // Trusted CDP mouse click — Glif ignores page-level synthetic clicks for 2FA rows
        if (string.Equals(channel, "cdp-click", StringComparison.OrdinalIgnoreCase) &&
            root.TryGetProperty("data", out var clickData) &&
            clickData.ValueKind == JsonValueKind.Object)
        {
            double x = clickData.TryGetProperty("x", out var xv) ? xv.GetDouble() : 0;
            double y = clickData.TryGetProperty("y", out var yv) ? yv.GetDouble() : 0;
            _ = CdpMouseClickAsync(x, y);
        }

        // Host owns the full-page Google auth cover (WebView2 HWND airspace)
        if (string.Equals(channel, "auth:captcha", StringComparison.OrdinalIgnoreCase) &&
            root.TryGetProperty("data", out var captchaData) &&
            captchaData.ValueKind == JsonValueKind.Object)
        {
            var active = captchaData.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True;
            HandleAuthOverlayCommand(show: !active, captcha: active, done: false);
        }
        else if (string.Equals(channel, "auth:auto-login", StringComparison.OrdinalIgnoreCase) &&
                 root.TryGetProperty("data", out var alData) &&
                 alData.ValueKind == JsonValueKind.Object)
        {
            var done = alData.TryGetProperty("done", out var doneEl) && doneEl.ValueKind == JsonValueKind.True;
            var captcha = alData.TryGetProperty("captcha", out var capEl) && capEl.ValueKind == JsonValueKind.True;
            var overlay = alData.TryGetProperty("overlay", out var ovEl) && ovEl.ValueKind == JsonValueKind.True;
            HandleAuthOverlayCommand(show: overlay || (!done && !captcha && _onGoogleAuth), captcha: captcha, done: done);
        }

        PostToShell(new
        {
            type = "flow-event",
            @event = "ipc-message",
            channel,
            args = data == null ? Array.Empty<object>() : new[] { data }
        });
    }

    async Task FillTotpAsync(string? otp)
    {
        try
        {
            if (FlowView.CoreWebView2 == null) return;
            if (string.IsNullOrWhiteSpace(otp)) return;
            var code = JsString(otp);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (FlowView.CoreWebView2 == null) return;
                var src = FlowView.CoreWebView2.Source ?? "";
                // TOTP UI also appears on accounts.youtube.com/SetSID (no /challenge/totp in URL)
                var looksAuthHost =
                    src.Contains("accounts.google.com", StringComparison.OrdinalIgnoreCase) ||
                    src.Contains("accounts.youtube.com", StringComparison.OrdinalIgnoreCase);
                if (!looksAuthHost) return;

                var script = $@"(() => {{
  const otp = {code};
  const visible = (el) => {{
    if (!el) return false;
    const r = el.getBoundingClientRect();
    if (r.width <= 2 || r.height <= 2) return false;
    const s = getComputedStyle(el);
    return s.display !== 'none' && s.visibility !== 'hidden' && Number(s.opacity) !== 0;
  }};
  const el =
    Array.from(document.querySelectorAll('input[name=""totpPin""], input#totpPin, input[autocomplete=""one-time-code""]')).find(visible) ||
    Array.from(document.querySelectorAll('input')).find(i => {{
      if (!visible(i) || i.type === 'hidden' || i.type === 'checkbox' || i.type === 'password') return false;
      const b = ((i.getAttribute('aria-label')||'') + ' ' + (i.placeholder||'') + ' ' + (i.name||'') + ' ' + (i.id||'')).toLowerCase();
      return /code|totp|otp/.test(b) || i.autocomplete === 'one-time-code';
    }}) ||
    document.querySelector('input[name=""totpPin""], input#totpPin');
  if (!el || !visible(el)) return 'no-input';
  const already = (el.value || '').replace(/\s+/g,'') === String(otp).replace(/\s+/g,'');
  if (!already) {{
    const desc = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value');
    const setter = desc && desc.set;
    try {{ el.focus(); el.click(); }} catch (e) {{}}
    if (setter) setter.call(el, otp); else el.value = otp;
    try {{ el.dispatchEvent(new InputEvent('input', {{ bubbles: true, cancelable: true, data: String(otp), inputType: 'insertText' }})); }}
    catch (e) {{ el.dispatchEvent(new Event('input', {{ bubbles: true }})); }}
    el.dispatchEvent(new Event('change', {{ bubbles: true }}));
    try {{ el.dispatchEvent(new KeyboardEvent('keyup', {{ bubbles: true, key: '6' }})); }} catch (e) {{}}
  }}
  setTimeout(() => {{
    if (!el.isConnected) return;
    const val = (el.value || '').replace(/\s+/g, '');
    if (val.length < 6) return;
    const now = Date.now();
    if (now - (window.__flowLastTotpSubmitAt || 0) < 2400) return;
    window.__flowLastTotpSubmitAt = now;
    const btn =
      document.querySelector('#totpNext button') ||
      document.querySelector('#totpNext [role=""button""]') ||
      Array.from(document.querySelectorAll('button, div[role=""button""]')).find(b => visible(b) && /^\\s*next\\s*$/i.test((b.innerText || b.textContent || '').trim())) ||
      document.querySelector('#totpNext');
    if (btn) {{
      try {{ btn.removeAttribute('disabled'); btn.setAttribute('aria-disabled','false'); }} catch (e) {{}}
      try {{ btn.focus(); }} catch (e) {{}}
      try {{
        const r = btn.getBoundingClientRect();
        const cx = r.left + r.width / 2;
        const cy = r.top + r.height / 2;
        for (const evType of ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'click']) {{
          btn.dispatchEvent(new MouseEvent(evType, {{ bubbles: true, cancelable: true, view: window, clientX: cx, clientY: cy, button: 0, buttons: 1 }}));
        }}
      }} catch (e) {{}}
      try {{ btn.click(); }} catch (e) {{}}
    }} else {{
      try {{
        el.focus();
        const opts = {{ key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true, cancelable: true }};
        el.dispatchEvent(new KeyboardEvent('keydown', opts));
        el.dispatchEvent(new KeyboardEvent('keypress', opts));
        el.dispatchEvent(new KeyboardEvent('keyup', opts));
        if (el.form) el.form.requestSubmit();
      }} catch (e) {{}}
    }}
  }}, 650);
  return (already ? 'already-click:' : 'filled:') + (el.value || '').length;
}})()";
                var result = await FlowView.CoreWebView2.ExecuteScriptAsync(script);
                Debug.WriteLine($"[FillTotp#{attempt}] {result}");
                if (result == null || !result.Contains("no-input", StringComparison.OrdinalIgnoreCase))
                    break;
                await Task.Delay(550);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("FillTotp: " + ex.Message);
        }
    }
    async Task CdpMouseClickAsync(double x, double y)
    {
        if (DebugFillOnlyNoClicks)
        {
            Debug.WriteLine($"[CdpClick] skipped (fill-only debug) {x},{y}");
            return;
        }
        try
        {
            if (FlowView.CoreWebView2 == null) return;
            if (x <= 0 || y <= 0) return;
            var pressed = $"{{\"type\":\"mousePressed\",\"x\":{(int)Math.Round(x)},\"y\":{(int)Math.Round(y)},\"button\":\"left\",\"clickCount\":1}}";
            var released = $"{{\"type\":\"mouseReleased\",\"x\":{(int)Math.Round(x)},\"y\":{(int)Math.Round(y)},\"button\":\"left\",\"clickCount\":1}}";
            await FlowView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", pressed);
            await Task.Delay(40);
            await FlowView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", released);
            Debug.WriteLine($"[CdpClick] {x},{y}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine("CdpMouseClick: " + ex.Message);
        }
    }

    async Task HandleShellCmd(JsonElement root)
    {
        var cmd = root.TryGetProperty("cmd", out var c) ? c.GetString() : "";
        switch (cmd)
        {
            case "navigate":
            {
                var url = root.TryGetProperty("url", out var u) ? u.GetString() : "about:blank";
                if (string.IsNullOrWhiteSpace(url) || url.Contains("demo-flow") || url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                    url = "https://flow.google.com/";
                // Skip useless blank navigations — they abort the next real load on some devices
                if (string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase))
                    break;
                _ = NavigateFlowSafeAsync(url);
                break;
            }
            case "chromeHeight":
            {
                var h = root.TryGetProperty("height", out var hv) ? hv.GetDouble() : ChromeHeight;
                if (h < 48) h = ChromeHeight;
                _chromeHeight = h;
                Dispatcher.Invoke(() =>
                {
                    if (_shellMode != "full")
                    {
                        ShellView.Height = _chromeHeight;
                        SyncBulkLayout();
                    }
                });
                break;
            }
            case "reload":
            {
                var ignore = root.TryGetProperty("ignoreCache", out var ic) && ic.GetBoolean();
                if (FlowView.CoreWebView2 != null)
                {
                    if (ignore)
                        _ = FlowView.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.reload", "{\"ignoreCache\":true}");
                    else
                        FlowView.CoreWebView2.Reload();
                }
                break;
            }
            case "stop":
                FlowView.CoreWebView2?.Stop();
                break;
            case "zoom":
            {
                if (root.TryGetProperty("factor", out var f) && FlowView.CoreWebView2 != null)
                    FlowView.ZoomFactor = f.GetDouble();
                break;
            }
            case "sendToFlow":
            {
                var channel = root.TryGetProperty("channel", out var ch) ? ch.GetString() : "";
                object? data = null;
                if (root.TryGetProperty("data", out var d))
                    data = JsonSerializer.Deserialize<object>(d.GetRawText());
                PostToFlow(new { type = "toGuest", channel, data });
                // Also keep host-side creds + force autofill when credentials are applied
                if (string.Equals(channel, "apply-credentials", StringComparison.OrdinalIgnoreCase) &&
                    root.TryGetProperty("data", out var credData) &&
                    credData.ValueKind == JsonValueKind.Object)
                {
                    if (credData.TryGetProperty("email", out var em))
                        _flowCredEmail.Set(em.GetString());
                    if (credData.TryGetProperty("password", out var pw))
                        _flowCredPassword.Set(pw.GetString());
                    if (credData.TryGetProperty("targetUrl", out var tu))
                        _flowCredTarget = tu.GetString();
                    if (credData.TryGetProperty("imageOnly", out var ioEl))
                        _flowCredImageOnly = ioEl.ValueKind == JsonValueKind.True;
                    if (credData.TryGetProperty("serverId", out var srvEl) && srvEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(srvEl.GetString()))
                        _flowCredServerId = srvEl.GetString()!;
                    PostToBulkAndWorkflow(new { type = "veo-account-mode", imageOnly = _flowCredImageOnly });
                    if (FlowView.CoreWebView2 != null)
                    {
                        var imgFlag = _flowCredImageOnly ? "true" : "false";
                        var srvStr = JsString(!string.IsNullOrWhiteSpace(_flowCredServerId) ? _flowCredServerId : _activeFlowServerId);
                        _ = FlowView.CoreWebView2.ExecuteScriptAsync($"window.__flowSetImageOnlyMode && window.__flowSetImageOnlyMode({imgFlag}, {srvStr});");
                    }
                    var url = FlowView.CoreWebView2?.Source ?? "";
                    _ = TryHostGoogleAutofillAsync(url);
                }
                break;
            }
            case "setFlowCreds":
            {
                if (root.TryGetProperty("email", out var em2))
                    _flowCredEmail.Set(em2.GetString());
                if (root.TryGetProperty("password", out var pw2))
                    _flowCredPassword.Set(pw2.GetString());
                if (root.TryGetProperty("targetUrl", out var tu2))
                    _flowCredTarget = tu2.GetString();
                if (root.TryGetProperty("imageOnly", out var ioEl2))
                    _flowCredImageOnly = ioEl2.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("serverId", out var srvEl2) && srvEl2.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(srvEl2.GetString()))
                    _flowCredServerId = srvEl2.GetString()!;
                PostToBulkAndWorkflow(new { type = "veo-account-mode", imageOnly = _flowCredImageOnly });
                if (FlowView.CoreWebView2 != null)
                {
                    var imgFlag = _flowCredImageOnly ? "true" : "false";
                    var srvStr2 = JsString(!string.IsNullOrWhiteSpace(_flowCredServerId) ? _flowCredServerId : _activeFlowServerId);
                    _ = FlowView.CoreWebView2.ExecuteScriptAsync($"window.__flowSetImageOnlyMode && window.__flowSetImageOnlyMode({imgFlag}, {srvStr2});");
                }
                var url2 = FlowView.CoreWebView2?.Source ?? "";
                _ = TryHostGoogleAutofillAsync(url2);
                break;
            }
            case "prepareToolSwitch":
            {
                var targetUrl = root.TryGetProperty("url", out var tuEl) ? tuEl.GetString() : "";
                StartToolTransitionCover(targetUrl);
                break;
            }
            case "clearFlowAppCookies":
            {
                await ClearFlowOnlyCookiesAsync();
                break;
            }
            case "cdpClick":
            {
                double x = root.TryGetProperty("x", out var xv) ? xv.GetDouble() : 0;
                double y = root.TryGetProperty("y", out var yv) ? yv.GetDouble() : 0;
                _ = CdpMouseClickAsync(x, y);
                break;
            }
            case "fillOtp":
            {
                var otp = root.TryGetProperty("otp", out var otpEl) ? otpEl.GetString() : "";
                _ = FillTotpAsync(otp);
                break;
            }
            case "shellMode":
            {
                var mode = root.TryGetProperty("mode", out var m) ? m.GetString() : "chrome";
                SetShellMode(mode == "full" ? "full" : "chrome");
                break;
            }
            case "toggleBulkPanel":
            {
                ToggleBulkPanel();
                break;
            }
            case "authOverlay":
            {
                var show = root.TryGetProperty("show", out var s) && s.ValueKind == JsonValueKind.True;
                var captcha = root.TryGetProperty("captcha", out var cEl) && cEl.ValueKind == JsonValueKind.True;
                var done = root.TryGetProperty("done", out var dEl) && dEl.ValueKind == JsonValueKind.True;
                HandleAuthOverlayCommand(show, captcha, done);
                break;
            }
            case "startFileDrag":
            {
                var fp = root.TryGetProperty("filePath", out var fpEl) ? fpEl.GetString() : null;
                StartNativeFileDrag(fp);
                break;
            }
            case "openDownloadedFile":
            {
                var fp = root.TryGetProperty("filePath", out var fpEl) ? fpEl.GetString() : null;
                OpenDownloadedFile(fp);
                break;
            }
        }
        await Task.CompletedTask;
    }

    async Task<object?> HandleInvoke(string cmd, JsonElement payload)
    {
        switch (cmd)
        {
            case "getConfig":
                return new
                {
                    serverUrl = string.IsNullOrWhiteSpace(_config.ServerUrl)
                        ? AppConfig.DefaultServerUrl
                        : _config.ServerUrl,
                    authToken = _config.AuthToken,
                    user = _config.User,
                    activeServer = _config.ActiveServer,
                    zoomLevel = _config.ZoomLevel
                };
            case "saveServerUrl":
            {
                var url = payload.TryGetProperty("url", out var u) ? u.GetString() : null;
                if (!string.IsNullOrWhiteSpace(url))
                {
                    _config.ServerUrl = url!;
                    _config.Save();
                }
                return new { success = true };
            }
            case "saveSession":
            {
                if (payload.TryGetProperty("token", out var t))
                    _config.AuthToken = t.GetString();
                if (payload.TryGetProperty("user", out var user))
                    _config.User = user.Clone();
                if (payload.TryGetProperty("activeServer", out var server))
                    _config.ActiveServer = server.Clone();
                string? vaultPassword = null;
                if (payload.TryGetProperty("vaultPassword", out var vp) && vp.ValueKind == JsonValueKind.String)
                    vaultPassword = vp.GetString();
                _config.SanitizeSecrets();
                _config.Save(vaultPassword);
                return new { success = true };
            }
            case "clearSession":
                _config.AuthToken = null;
                _config.User = null;
                _config.ActiveServer = null;
                _config.Save();
                return new { success = true };
            case "clearPartitionSession":
                await ClearFlowSessionAsync();
                return new { success = true };
            case "minimize":
                WindowState = WindowState.Minimized;
                return new { success = true };
            case "maximize":
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                return new { success = true };
            case "close":
                Close();
                return new { success = true };
            case "showInFolder":
            {
                var path = payload.TryGetProperty("filePath", out var fp) ? fp.GetString() : null;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = "/select,\"" + path + "\"",
                        UseShellExecute = true
                    });
                }
                return new { success = true };
            }
            case "openDownloadedFile":
            {
                var path = payload.TryGetProperty("filePath", out var fp) ? fp.GetString() : null;
                var ok = OpenDownloadedFile(path);
                return new { success = ok };
            }
            case "startFileDrag":
            {
                var path = payload.TryGetProperty("filePath", out var fp) ? fp.GetString() : null;
                var ok = StartNativeFileDrag(path);
                return new { success = ok };
            }
            case "executeFlow":
            {
                var code = payload.TryGetProperty("code", out var c) ? c.GetString() : "null";
                if (FlowView.CoreWebView2 == null) return null;
                var result = await FlowView.CoreWebView2.ExecuteScriptAsync(code ?? "null");
                try { return JsonSerializer.Deserialize<object>(result); }
                catch { return result; }
            }
            case "credGenerateKey":
                return new { clientPublicKey = _credChannel.GenerateClientPublicKey() };
            case "credEstablish":
            {
                var channelId = payload.TryGetProperty("channelId", out var cid) ? cid.GetString() : null;
                var serverPublicKey = payload.TryGetProperty("serverPublicKey", out var spk) ? spk.GetString() : null;
                if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(serverPublicKey))
                    throw new ArgumentException("channelId and serverPublicKey required");
                if (payload.TryGetProperty("serverTime", out var stEl) && stEl.ValueKind == JsonValueKind.Number && stEl.TryGetInt64(out var stMs))
                {
                    _credChannel.SetServerTime(stMs);
                    SecurityGuard.SetServerTime(stMs);
                }
                _credChannel.Establish(channelId!, serverPublicKey!);
                return new { success = true, channelId = _credChannel.ChannelId };
            }
            case "credSetServerTime":
            {
                if (payload.TryGetProperty("serverTime", out var stEl) && stEl.ValueKind == JsonValueKind.Number && stEl.TryGetInt64(out var stMs))
                {
                    _credChannel.SetServerTime(stMs);
                    SecurityGuard.SetServerTime(stMs);
                }
                return new { success = true };
            }
            case "credMac":
            {
                var attemptId = payload.TryGetProperty("attemptId", out var aid) ? aid.GetString() : "";
                var stage = payload.TryGetProperty("stage", out var st) ? st.GetString() : "";
                return _credChannel.Mac(attemptId ?? "", stage ?? "");
            }
            case "credDecrypt":
            {
                var ct = payload.TryGetProperty("ciphertext", out var ctel) ? ctel.GetString() : null;
                var nonce = payload.TryGetProperty("nonce", out var nel) ? nel.GetString() : null;
                if (string.IsNullOrWhiteSpace(ct) || string.IsNullOrWhiteSpace(nonce))
                    throw new ArgumentException("ciphertext and nonce required");
                return new { plaintext = _credChannel.DecryptSealed(ct!, nonce!) };
            }
            case "credClear":
                _credChannel.Clear();
                return new { success = true };
            case "switchFlowCookieProfile":
            {
                var fromId = payload.TryGetProperty("fromServerId", out var fEl) && fEl.ValueKind == JsonValueKind.String
                    ? fEl.GetString()
                    : null;
                var toId = payload.TryGetProperty("toServerId", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString()
                    : null;
                var restored = await SwitchFlowServerCookieProfileAsync(fromId, toId);
                return new { success = true, restored };
            }
            case "getDeviceId":
            {
                long? srvTime = null;
                string apiVer = "v14";
                if (payload.ValueKind == JsonValueKind.Object)
                {
                    if (payload.TryGetProperty("serverTime", out var stEl) &&
                        stEl.ValueKind == JsonValueKind.Number &&
                        stEl.TryGetInt64(out var stMs))
                    {
                        srvTime = stMs;
                    }
                    if (payload.TryGetProperty("apiVersion", out var avEl) &&
                        avEl.ValueKind == JsonValueKind.String)
                    {
                        var s = avEl.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) apiVer = s.Trim().ToLowerInvariant();
                    }
                }
                return SecurityGuard.CreateClientAttestation(GetStableDeviceId(), AppVersion(), srvTime, apiVer);
            }
            case "v15Status":
                return new { json = Security.DeviceIdentityV15.Status() };
            case "v15SetServerTime":
            {
                if (payload.ValueKind == JsonValueKind.Object &&
                    payload.TryGetProperty("serverTime", out var stEl) &&
                    stEl.ValueKind == JsonValueKind.Number && stEl.TryGetInt64(out var stMs))
                    Security.DeviceIdentityV15.SetServerTime(stMs);
                return new { success = true };
            }
            case "v15PrepareRegister":
            {
                var u = payload.TryGetProperty("username", out var uEl) ? uEl.GetString() : "";
                var p = payload.TryGetProperty("password", out var pEl) ? pEl.GetString() : "";
                return new { json = Security.DeviceIdentityV15.PrepareRegister(u ?? "", p ?? "") };
            }
            case "v15MarkRegistered":
                Security.DeviceIdentityV15.MarkRegistered();
                return new { success = true };
            case "v15Prepare":
            {
                var path = payload.TryGetProperty("path", out var pathEl) ? pathEl.GetString() : "";
                var method = payload.TryGetProperty("method", out var mEl) ? mEl.GetString() : "POST";
                string? body = null;
                if (payload.TryGetProperty("body", out var bEl) && bEl.ValueKind == JsonValueKind.String)
                    body = bEl.GetString();
                return new { json = Security.DeviceIdentityV15.Prepare(path ?? "", method ?? "POST", body) };
            }
            case "v15Open":
            {
                var text = payload.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : "";
                return new { plaintext = Security.DeviceIdentityV15.Open(text ?? "") };
            }
            case "v15AntiDebug":
                return new { tool = Security.DeviceIdentityV15.AntiDebugScan() };
            default:
                throw new InvalidOperationException("Unknown command: " + cmd);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHParseDisplayName(
        string pszName,
        IntPtr pbc,
        out IntPtr ppidl,
        uint sfgaoIn,
        out uint psfgaoOut);

    [DllImport("shell32.dll")]
    static extern int SHCreateDataObject(
        IntPtr pidlFolder,
        uint cidl,
        IntPtr[] apidl,
        IntPtr pdtInner,
        ref Guid riid,
        out IntPtr ppv);

    [DllImport("shell32.dll")]
    static extern int SHDoDragDrop(
        IntPtr hwnd,
        IntPtr pdtobj,
        IntPtr pdsrc,
        uint dwEffect,
        out uint pdwEffect);

    [DllImport("ole32.dll")]
    static extern void CoTaskMemFree(IntPtr pv);

    bool OpenDownloadedFile(string? filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return false;
            Process.Start(new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("OpenDownloadedFile error: " + ex.Message);
            return false;
        }
    }

    bool StartNativeFileDrag(string? filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return false;
            var fullPath = Path.GetFullPath(filePath);
            Dispatcher.Invoke(() =>
            {
                if (_shellMode == "full")
                    SetShellMode("chrome");
            });

            var thread = new Thread(() =>
            {
                try
                {
                    Thread.Sleep(60);
                    var hr = SHParseDisplayName(fullPath, IntPtr.Zero, out var pidl, 0, out _);
                    if (hr < 0 || pidl == IntPtr.Zero) return;
                    try
                    {
                        var iidDataObject = new Guid("0000010E-0000-0000-C000-000000000046");
                        hr = SHCreateDataObject(IntPtr.Zero, 1, new[] { pidl }, IntPtr.Zero, ref iidDataObject, out var dataObj);
                        if (hr < 0 || dataObj == IntPtr.Zero) return;
                        try
                        {
                            const uint dropEffectCopyOrLink = 1 | 4; // DROPEFFECT_COPY | DROPEFFECT_LINK
                            SHDoDragDrop(IntPtr.Zero, dataObj, IntPtr.Zero, dropEffectCopyOrLink, out _);
                        }
                        finally
                        {
                            Marshal.Release(dataObj);
                        }
                    }
                    finally
                    {
                        CoTaskMemFree(pidl);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[NativeFileDrag] worker error: " + ex.Message);
                }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[NativeFileDrag] error: " + ex.Message);
            return false;
        }
    }

    /// <summary>Real EXE version (from csproj Version) for X-Flow-Client and the toolbar label.</summary>
    static string AppVersion()
    {
        var v = typeof(MainWindow).Assembly.GetName().Version;
        if (v == null) return "0.0.0";
        // Keep a trailing point-release (e.g. 8.0.19.1) visible in X-Flow-Client / the
        // toolbar label; older 3-part versions (Revision 0) still render as before.
        return v.Revision > 0
            ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}"
            : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    static string GetStableDeviceId()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Cryptography");
            var guid = key?.GetValue("MachineGuid") as string;
            if (!string.IsNullOrWhiteSpace(guid) && guid.Length >= 16)
                return "win-" + guid.Trim();
        }
        catch { /* fall through */ }
        var fallback = $"{Environment.MachineName}|{Environment.UserName}|{Environment.OSVersion.VersionString}";
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(fallback));
        return "win-" + Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    static bool IsGooglePrimaryAuthCookie(SavedCookieDto cookie)
    {
        if (string.IsNullOrWhiteSpace(cookie.Name) || string.IsNullOrWhiteSpace(cookie.Value)) return false;
        var dom = (cookie.Domain ?? "").Trim().TrimStart('.').ToLowerInvariant();
        if (dom != "google.com" && !dom.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase))
            return false;
        return string.Equals(cookie.Name, "SID", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(cookie.Name, "__Secure-1PSID", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(cookie.Name, "__Secure-3PSID", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsFlowAppCookieDomain(string? domain)
    {
        var dom = (domain ?? "").Trim().TrimStart('.').ToLowerInvariant();
        return dom == "flow.google.com" ||
               dom.EndsWith(".flow.google.com", StringComparison.OrdinalIgnoreCase) ||
               dom == "labs.google" ||
               dom.EndsWith(".labs.google", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsFlowSessionAuthCookieName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.ToLowerInvariant();
        return n.Contains("session") || n.Contains("token") || n.Contains("auth") || n.Contains("sid");
    }

    static bool IsValidIsolatedCookieSnapshot(List<SavedCookieDto>? list)
    {
        if (list == null || list.Count == 0) return false;
        return list.Exists(IsGooglePrimaryAuthCookie);
    }

    static string GetPrimaryGoogleSid(List<SavedCookieDto>? list)
    {
        if (list == null || list.Count == 0) return "";
        foreach (var c in list)
        {
            if (c == null || string.IsNullOrWhiteSpace(c.Value)) continue;
            var dom = (c.Domain ?? "").Trim().TrimStart('.').ToLowerInvariant();
            if (dom != "google.com" && !dom.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(c.Name, "SID", StringComparison.OrdinalIgnoreCase))
                return c.Value.Trim();
        }
        foreach (var c in list)
        {
            if (c != null && IsGooglePrimaryAuthCookie(c) && !string.IsNullOrWhiteSpace(c.Value))
                return c.Value.Trim();
        }
        return "";
    }

    bool DoesSidBelongToAnotherServer(string targetServerId, string? sid)
    {
        if (string.IsNullOrWhiteSpace(targetServerId) || string.IsNullOrWhiteSpace(sid))
            return false;
        foreach (var kv in _flowServerCookies)
        {
            if (string.Equals(kv.Key, targetServerId, StringComparison.OrdinalIgnoreCase))
                continue;
            var otherSid = GetPrimaryGoogleSid(kv.Value);
            if (!string.IsNullOrWhiteSpace(otherSid) && string.Equals(otherSid, sid, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    string FlowServerCookiesFilePath => Path.Combine(_flowUserData, "flow-isolated-sessions-v4.json");
    string FlowActiveJarOwnerFilePath => Path.Combine(_flowUserData, "flow-active-jar-owner-v4.txt");

    void SaveActiveJarOwnerToDisk(string? serverId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_flowUserData)) return;
            Directory.CreateDirectory(_flowUserData);
            File.WriteAllText(FlowActiveJarOwnerFilePath, serverId ?? "");
        }
        catch { /* ignore */ }
    }

    void LoadSavedFlowServerCookiesFromDisk()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_flowUserData)) return;

            // Purge legacy contaminated v2/v3 session files
            foreach (var oldName in new[] { "flow-isolated-sessions-v2.json", "flow-isolated-sessions-v3.json" })
            {
                var oldPath = Path.Combine(_flowUserData, oldName);
                try { if (File.Exists(oldPath)) File.Delete(oldPath); } catch { /* ignore */ }
            }

            if (File.Exists(FlowActiveJarOwnerFilePath))
            {
                try
                {
                    var ownerId = (File.ReadAllText(FlowActiveJarOwnerFilePath) ?? "").Trim();
                    if (!string.IsNullOrWhiteSpace(ownerId))
                        _activeFlowServerId = ownerId;
                }
                catch { /* ignore */ }
            }

            var file = FlowServerCookiesFilePath;
            if (!File.Exists(file)) return;
            var json = File.ReadAllText(file);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, List<SavedCookieDto>>>(json);
            if (loaded == null) return;
            _flowServerCookies.Clear();

            var sidCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in loaded)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || !IsValidIsolatedCookieSnapshot(kv.Value))
                    continue;
                var sid = GetPrimaryGoogleSid(kv.Value);
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    sidCounts.TryGetValue(sid, out var cnt);
                    sidCounts[sid] = cnt + 1;
                }
            }

            foreach (var kv in loaded)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || !IsValidIsolatedCookieSnapshot(kv.Value))
                    continue;
                var sid = GetPrimaryGoogleSid(kv.Value);
                // Discard any contaminated snapshots that share an identical Google SID across multiple servers
                if (!string.IsNullOrWhiteSpace(sid) && sidCounts.TryGetValue(sid, out var cnt) && cnt > 1)
                    continue;
                _flowServerCookies[kv.Key] = kv.Value;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("LoadSavedFlowServerCookiesFromDisk: " + ex.Message);
        }
    }

    void SaveFlowServerCookiesToDisk()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_flowUserData)) return;
            Directory.CreateDirectory(_flowUserData);
            var json = JsonSerializer.Serialize(_flowServerCookies);
            File.WriteAllText(FlowServerCookiesFilePath, json);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("SaveFlowServerCookiesToDisk: " + ex.Message);
        }
    }

    async Task<List<SavedCookieDto>> ReadCurrentCookieSnapshotAsync()
    {
        var list = new List<SavedCookieDto>();
        if (FlowView.CoreWebView2 == null) return list;
        var allCookies = await FlowView.CoreWebView2.CookieManager.GetCookiesAsync("");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nowUtc = DateTime.UtcNow;

        foreach (var c in allCookies)
        {
            if (string.IsNullOrEmpty(c.Name) || string.IsNullOrEmpty(c.Value)) continue;
            if (!c.IsSession && c.Expires != default)
            {
                var expUtc = c.Expires.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(c.Expires, DateTimeKind.Utc)
                    : c.Expires.ToUniversalTime();
                if (expUtc <= nowUtc) continue;
            }
            var key = $"{c.Name}|{c.Domain}|{c.Path}";
            if (!seen.Add(key)) continue;
            list.Add(new SavedCookieDto
            {
                Name = c.Name,
                Value = c.Value,
                Domain = c.Domain,
                Path = string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path,
                Expires = c.Expires,
                IsSession = c.IsSession,
                IsHttpOnly = c.IsHttpOnly,
                IsSecure = c.IsSecure,
                SameSite = c.SameSite.ToString()
            });
        }
        return list;
    }

    async Task SaveCurrentFlowCookiesForServerAsync(string? serverId, bool allowBlankSource = false, bool fromSwitch = false)
    {
        if (FlowView.CoreWebView2 == null || string.IsNullOrWhiteSpace(serverId)) return;
        if (_switchingCookieProfile && !fromSwitch) return;
        try
        {
            var curUrl = (FlowView.CoreWebView2.Source ?? "").ToLowerInvariant();
            if (_onGoogleAuth || _authLoginActive || IsGoogleAuthRelatedUrl(curUrl)) return;
            if (curUrl.Contains("/about") || curUrl.Contains("/landing")) return;

            if (!allowBlankSource)
            {
                if (string.IsNullOrWhiteSpace(curUrl) || curUrl == "about:blank") return;
                var isOnAuthenticatedWorkspace =
                    curUrl.Contains("labs.google/fx") ||
                    curUrl.Contains("flow.google.com") ||
                    curUrl.Contains("gemini.google.com");
                if (!isOnAuthenticatedWorkspace) return;
            }

            // Snapshot the ENTIRE cookie jar (.google.com, accounts.google.com, labs.google, flow.google.com, gemini.google.com)
            // so this server account is 100% isolated with its own Google + Flow cookies!
            var list = await ReadCurrentCookieSnapshotAsync();
            if (!IsValidIsolatedCookieSnapshot(list))
            {
                return;
            }

            var sid = GetPrimaryGoogleSid(list);
            if (string.IsNullOrWhiteSpace(sid) || DoesSidBelongToAnotherServer(serverId, sid))
            {
                Debug.WriteLine($"[CookieIsolation] Refusing to save SID belonging to another server into {serverId}");
                return;
            }

            _flowServerCookies[serverId] = list;
            SaveFlowServerCookiesToDisk();
            SaveActiveJarOwnerToDisk(serverId);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("SaveCurrentFlowCookiesForServer: " + ex.Message);
        }
    }

    async Task ClearFlowOriginStorageForSwitchAsync()
    {
        if (FlowView.CoreWebView2 == null) return;
        var origins = new[]
        {
            "https://labs.google",
            "https://flow.google.com",
            "https://accounts.google.com",
            "https://gemini.google.com"
        };
        foreach (var origin in origins)
        {
            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    origin,
                    storageTypes = "cookies,session_storage,indexeddb,cache_storage,service_workers"
                });
                await FlowView.CoreWebView2.CallDevToolsProtocolMethodAsync("Storage.clearDataForOrigin", payload);
            }
            catch { /* ignore */ }
        }
    }

    async Task<bool> SwitchFlowServerCookieProfileAsync(string? fromServerId, string? toServerId)
    {
        if (FlowView.CoreWebView2 == null) return false;
        _switchingCookieProfile = true;
        try
        {
            var prevId = !string.IsNullOrWhiteSpace(_activeFlowServerId) ? _activeFlowServerId : "";
            var nextId = toServerId ?? "";
            var isSameServer = !string.IsNullOrWhiteSpace(nextId) &&
                               !string.IsNullOrWhiteSpace(prevId) &&
                               string.Equals(prevId, nextId, StringComparison.OrdinalIgnoreCase);

            // 1. Snapshot current cookies for prevId ONLY if prevId was actively owned by this jar
            if (!string.IsNullOrWhiteSpace(prevId) && !isSameServer)
            {
                var curUrl = (FlowView.CoreWebView2.Source ?? "").ToLowerInvariant();
                var onWorkspace = curUrl.Contains("labs.google/fx") || curUrl.Contains("flow.google.com") || curUrl.Contains("gemini.google.com");
                if (onWorkspace)
                {
                    await SaveCurrentFlowCookiesForServerAsync(prevId, allowBlankSource: false, fromSwitch: true);
                }
            }

            // 2. If staying on the SAME server and the active CookieManager already holds valid Google auth cookies
            // that belong to nextId (and not another server), keep them in place.
            if (isSameServer)
            {
                var currentList = await ReadCurrentCookieSnapshotAsync();
                var curSid = GetPrimaryGoogleSid(currentList);
                var matchesSavedOrNew = !_flowServerCookies.TryGetValue(nextId, out var existingSaved) ||
                                        !IsValidIsolatedCookieSnapshot(existingSaved) ||
                                        string.Equals(curSid, GetPrimaryGoogleSid(existingSaved), StringComparison.Ordinal);
                if (IsValidIsolatedCookieSnapshot(currentList) &&
                    !string.IsNullOrWhiteSpace(curSid) &&
                    !DoesSidBelongToAnotherServer(nextId, curSid) &&
                    matchesSavedOrNew)
                {
                    _activeFlowServerId = nextId;
                    _flowCredServerId = nextId;
                    _flowServerCookies[nextId] = currentList;
                    SaveFlowServerCookiesToDisk();
                    SaveActiveJarOwnerToDisk(nextId);
                    return true;
                }
            }

            // 3. Switching servers (or current jar does not match nextId): stop active page and wipe ALL cookies + origin session state!
            try { FlowView.CoreWebView2.Stop(); } catch { /* ignore */ }
            await ClearFlowOriginStorageForSwitchAsync();
            FlowView.CoreWebView2.CookieManager.DeleteAllCookies();
            try { await FlowView.CoreWebView2.CallDevToolsProtocolMethodAsync("Network.clearBrowserCookies", "{}"); } catch { /* ignore */ }
            try
            {
                var stragglers = await FlowView.CoreWebView2.CookieManager.GetCookiesAsync("");
                foreach (var rem in stragglers)
                {
                    try { FlowView.CoreWebView2.CookieManager.DeleteCookie(rem); } catch { /* ignore */ }
                }
            }
            catch { /* ignore */ }
            await Task.Delay(50);

            _activeFlowServerId = nextId;
            _flowCredServerId = nextId;
            SaveActiveJarOwnerToDisk(nextId);

            // 4. If the target server has a valid isolated cookie jar saved, restore all of its cookies now
            if (!string.IsNullOrWhiteSpace(nextId) &&
                _flowServerCookies.TryGetValue(nextId, out var saved) &&
                IsValidIsolatedCookieSnapshot(saved) &&
                !DoesSidBelongToAnotherServer(nextId, GetPrimaryGoogleSid(saved)))
            {
                var nowUtc = DateTime.UtcNow;
                foreach (var sc in saved)
                {
                    try
                    {
                        var dom = sc.Name.StartsWith("__Host-", StringComparison.OrdinalIgnoreCase)
                            ? sc.Domain.TrimStart('.')
                            : sc.Domain;
                        var path = sc.Name.StartsWith("__Host-", StringComparison.OrdinalIgnoreCase)
                            ? "/"
                            : (string.IsNullOrWhiteSpace(sc.Path) ? "/" : sc.Path);
                        if (!sc.IsSession && sc.Expires != default)
                        {
                            var checkExp = sc.Expires.Kind == DateTimeKind.Unspecified
                                ? DateTime.SpecifyKind(sc.Expires, DateTimeKind.Utc)
                                : sc.Expires.ToUniversalTime();
                            if (checkExp <= nowUtc.AddMinutes(1))
                                continue;
                        }
                        var cookie = FlowView.CoreWebView2.CookieManager.CreateCookie(sc.Name, sc.Value, dom, path);
                        if (!sc.IsSession && sc.Expires != default)
                        {
                            var expUtc = sc.Expires.Kind == DateTimeKind.Unspecified
                                ? DateTime.SpecifyKind(sc.Expires, DateTimeKind.Utc)
                                : sc.Expires.ToUniversalTime();
                            if (expUtc > nowUtc.AddMinutes(1) && expUtc < nowUtc.AddYears(5))
                            {
                                cookie.Expires = expUtc;
                            }
                        }
                        cookie.IsHttpOnly = sc.IsHttpOnly;
                        cookie.IsSecure = sc.IsSecure || sc.Name.StartsWith("__Secure-", StringComparison.OrdinalIgnoreCase) || sc.Name.StartsWith("__Host-", StringComparison.OrdinalIgnoreCase);
                        if (Enum.TryParse<CoreWebView2CookieSameSiteKind>(sc.SameSite, true, out var sameSite))
                            cookie.SameSite = sameSite;
                        FlowView.CoreWebView2.CookieManager.AddOrUpdateCookie(cookie);
                    }
                    catch (Exception cookieEx)
                    {
                        Debug.WriteLine("RestoreFlowCookie error: " + cookieEx.Message);
                    }
                }
                await FlowView.CoreWebView2.CookieManager.GetCookiesAsync("");
                await Task.Delay(40);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("SwitchFlowServerCookieProfile: " + ex.Message);
            return false;
        }
        finally
        {
            _switchingCookieProfile = false;
        }
    }

    async Task ClearFlowOnlyCookiesAsync()
    {
        if (FlowView.CoreWebView2 == null) return;
        try
        {
            FlowView.CoreWebView2.CookieManager.DeleteAllCookies();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("ClearFlowOnlyCookies: " + ex.Message);
        }
        await Task.CompletedTask;
    }

    async Task ClearFlowSessionAsync()
    {
        _flowServerCookies.Clear();
        _activeFlowServerId = "";
        _flowCredServerId = "";
        _flowCredEmail.Clear();
        _flowCredPassword.Clear();
        try
        {
            if (!string.IsNullOrWhiteSpace(_flowUserData))
            {
                if (File.Exists(FlowServerCookiesFilePath))
                    File.Delete(FlowServerCookiesFilePath);
                if (File.Exists(FlowActiveJarOwnerFilePath))
                    File.Delete(FlowActiveJarOwnerFilePath);
            }
        }
        catch { /* ignore */ }

        // Keep sticky Google auth cover pinned during wipe if in workspace/login mode
        // so the browser/login page is never exposed for a few seconds during cookie clearing.
        var keepCoverDuringWipe = false;
        Dispatcher.Invoke(() =>
        {
            keepCoverDuringWipe = _shellMode != "full" || _authLoginActive || _onGoogleAuth || _toolTransitionCoverActive;
            _captchaActive = false;
            if (keepCoverDuringWipe)
            {
                SetAuthCoverCopy(MemGuard.Ob("H89yiTn0QQfxWembY9IbIb4jsQ=="), MemGuard.Ob("C8pngSX6Dye+VeGYbZsfMT/MYoY/7g8Bv16mhHreDjMuynmPa/tdBaJSpodh3BB/Nc31aO0="));
                _onGoogleAuth = true;
                _authLoginActive = true;
                _toolTransitionCoverActive = true;
            }
            else
            {
                _onGoogleAuth = false;
                _authLoginActive = false;
                _toolTransitionCoverActive = false;
            }
            ApplyAuthOverlayState();
        });

        if (FlowView.CoreWebView2 == null) return;
        try
        {
            FlowView.CoreWebView2.Stop();
            FlowView.CoreWebView2.Navigate("about:blank");
            await FlowView.CoreWebView2.Profile.ClearBrowsingDataAsync(
                CoreWebView2BrowsingDataKinds.AllProfile);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("ClearFlowSession: " + ex.Message);
        }

        // Always try cookie wipe for Google / Flow hosts
        try
        {
            var hosts = new[]
            {
                "https://accounts.google.com",
                "https://flow.google.com",
                "https://labs.google",
                "https://www.google.com",
                "https://google.com",
                "https://myaccount.google.com",
                "https://oauth2.googleapis.com"
            };
            foreach (var host in hosts)
            {
                var cookies = await FlowView.CoreWebView2.CookieManager.GetCookiesAsync(host);
                foreach (var cookie in cookies)
                    FlowView.CoreWebView2.CookieManager.DeleteCookie(cookie);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("ClearFlowCookies: " + ex.Message);
        }

        Dispatcher.Invoke(() =>
        {
            _captchaActive = false;
            if (keepCoverDuringWipe)
            {
                _onGoogleAuth = true;
                _authLoginActive = true;
                _toolTransitionCoverActive = true;
            }
            else
            {
                _onGoogleAuth = false;
                _authLoginActive = false;
                _toolTransitionCoverActive = false;
            }
            ApplyAuthOverlayState();
        });
    }

    static void TryHidePath(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
            var di = new DirectoryInfo(path);
            di.Attributes |= FileAttributes.Hidden | FileAttributes.System;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("TryHidePath: " + ex.Message);
        }
    }
}
