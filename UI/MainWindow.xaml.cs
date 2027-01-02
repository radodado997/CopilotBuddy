using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MahApps.Metro.Controls;
using GreenMagic;
using Styx;
using Styx.Common;
using Styx.CommonBot;
using Styx.Helpers;
using Styx.Logic.BehaviorTree;
using Styx.Logic.Profiles;
using Styx.Logic.Relogin;
using Styx.PartyGrind;
using Styx.WoWInternals;

using WpfFontFamily = System.Windows.Media.FontFamily;

namespace CopilotBuddy.UI
{
    /// <summary>
    /// Main window for CopilotBuddy - HB 5.4.8 style interface.
    /// </summary>
    public partial class MainWindow : MetroWindow
    {
        #region Fields

        private Memory? _memory;
        private ExecutorRand? _executor;
        private Paragraph? _logParagraph;
        private WpfFontFamily? _logFont;
        private int _logCount;
        private const int MaxLogLines = 1000;
        private bool _isRunning;
        // Automatic worker shutdown must preserve this; an explicit Stop cancels it.
        private bool _resumeBotAfterRelogin;
        private DispatcherTimer? _infoTimer;

        /// <summary>
        /// Mutex that claims ownership of the attached WoW process.
        /// Prevents another CopilotBuddy from attaching to the same WoW.
        /// HB 4.3.4 pattern: held for entire session lifetime.
        /// </summary>
        private Mutex? _processMutex;

        /// <summary>
        /// Selected WoW process ID from the process selector.
        /// null = pending selection, 0 = user cancelled.
        /// HB 4.3.4 pattern.
        /// </summary>
        private int? _selectedWoWProc;
        private int? _runningWorkerProcessId;

        #endregion

        #region Constructor

        public MainWindow()
        {
            InitializeComponent();

            // Setup logging
            InitializeLogging();

            // Setup info panel timer
            InitializeInfoTimer();

            // Log version (HB 4.3.4: "Honorbuddy v{0} started.")
            // AssemblyVersion is intentionally not set in .csproj (causes BAML crash under .NET 10).
            const string BotVersion = "1.6.7.6";
            Title = $"CopilotBuddy v{BotVersion}";
            Logging.Write("CopilotBuddy v{0} started. Original HonorBuddy by Apoc, raphus, highvoltz, bobby53, xanathos, chinajade, Natfoth. Ported to WotLK 3.3.5a by Likon69.", BotVersion);
        }

        #endregion

        #region Initialization

        private void InitializeLogging()
        {
            // Initialize RichTextBox
            rtbLog.Document.Blocks.Clear();
            _logParagraph = new Paragraph();
            rtbLog.Document.Blocks.Add(_logParagraph);
            _logFont = new WpfFontFamily("Consolas");
            _logCount = 0;

            // Setup log file path
            var logDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
            if (!Directory.Exists(logDir))
                Directory.CreateDirectory(logDir);
            var timestamp = DateTime.Now;
            Logging.LogFilePath = Path.Combine(logDir,
                $"{timestamp.Year}-{timestamp.Month:D2}-{timestamp.Day:D2}_{timestamp.Hour:D2}{timestamp.Minute:D2}_{Process.GetCurrentProcess().Id}.log");

            // Subscribe to logging events
            Logging.OnLogMessage += OnLogMessage;
        }

        private void InitializeInfoTimer()
        {
            _infoTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _infoTimer.Tick += (s, e) => UpdateInfoPanel();
            
            // Subscribe to StatusText changes — updates StatusBar like HB 4.3.4
            TreeRoot.OnStatusTextChanged += (sender, e) =>
            {
                Dispatcher.BeginInvoke(() => lblActivityText.Content = e.NewStatus ?? "Ready");
            };
            
            // Show default values immediately
            UpdateInfoPanel();
        }

        /// <summary>
        /// WPF best practice: restore window geometry here — fires when the Win32 handle is
        /// created but BEFORE the window is shown.  Position applied here takes effect on the
        /// first rendered pixel with no visual flash (unlike Window_Loaded which fires after
        /// the window is already visible and the XAML size has been applied).
        /// </summary>
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            try
            {
                var s = UISettings.Instance; // singleton already loaded in its ctor

                // Size — must be positive and non-default
                if (s.MainWindowWidth > 0)  this.Width  = s.MainWindowWidth;
                if (s.MainWindowHeight > 0) this.Height = s.MainWindowHeight;

                // Position — only restore if explicitly saved (-1 = never saved / first run)
                if (s.MainWindowLocationX >= 0) this.Left = s.MainWindowLocationX;
                if (s.MainWindowLocationY >= 0) this.Top  = s.MainWindowLocationY;

                // State — never restore Minimized (window would start hidden)
                if (s.MainWindowState != WindowState.Minimized)
                    this.WindowState = s.MainWindowState;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[UISettings] Failed to restore window geometry: " + ex.Message);
            }
        }

        private sealed class StartupInitializationException : Exception
        {
            public StartupInitializationException(Exception innerException)
                : base(innerException.Message, innerException)
            {
            }
        }

        // Startup (attach + EndScene hook publication) runs on a worker thread.  These
        // let Window_Closing cancel it and wait for it, so an attach can never publish a
        // hook after teardown has already started.
        private readonly CancellationTokenSource _startupCts = new CancellationTokenSource();
        private Task? _startupTask;
        private volatile bool _isClosing;
        private bool _closingHandled;

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // Window geometry is already restored in OnSourceInitialized above.
            // Only do non-geometry UI setup here.
            try
            {
                // Restore Enhanced Mode checkbox state
                if (UISettings.Instance.EnhancedMode)
                    EnhancedMode.IsChecked = true;
            }
            catch { /* Ignore errors on first run */ }

            SetStatus("Searching for WoW...");
            ToggleButtons(false);

            CancellationToken startupToken = _startupCts.Token;
            _startupTask = Task.Run(() =>
            {
                try
                {
                    bool omInitialized = false;
                    // Hold startup attachment ownership across ObjectManager.Initialize,
                    // ObjectManager.Me access, LoadSettings(), and RoutineManager.Init()
                    // so ShutdownForClosing cannot tear down ObjectManager mid-startup.
                    if (!FindAndAttachToWoW(startupToken, onAttached: () =>
                    {
                        if (!ObjectManager.IsInitialized)
                            return;

                        omInitialized = true;
                        Logging.Write("Attached to WoW with ID {0}", _selectedWoWProc!.Value);

                        // HB 6.2.3 smethod_3: Start minimize guard thread + event handlers
                        TreeRoot.Initialize();
                        BotEvents.OnBotStarted += BotEvents_OnBotStarted;
                        BotEvents.OnBotStopped += BotEvents_OnBotStopped;

                        // Auto-relogin: the monitor raises this after the in-world state is
                        // confirmed; resuming the previous routine/profile goes through the
                        // normal Start path below.
                        ReloginManager.ResumeBot -= ReloginManager_ResumeBot;
                        ReloginManager.ResumeBot += ReloginManager_ResumeBot;

                        if (startupToken.IsCancellationRequested || _isClosing)
                            return;

                        // Log character info (HB 4.3.4 pattern after attach)
                        if (ObjectManager.Me != null)
                        {
                            Logging.Write("Character is a level {0} {1} {2}",
                                ObjectManager.Me.Level,
                                ObjectManager.Me.Race,
                                ObjectManager.Me.Class);
                            // Honorbuddy 3.3.5a simply logged RealZoneText
                            Logging.Write("Current zone is {0}", ObjectManager.Me.RealZoneText);
                        }

                        if (startupToken.IsCancellationRequested || _isClosing)
                            return;

                        // Reinitialize and load settings for this character (HB 4.3.4 pattern)
                        LoadSettings();

                        if (startupToken.IsCancellationRequested || _isClosing)
                            return;

                        // Initialize Combat Routines (compile and load from Routines folder)
                        // This must be done AFTER attachment when ObjectManager.Me is available
                        try
                        {
                            Styx.Logic.Combat.RoutineManager.Init();
                        }
                        catch (Exception ex)
                        {
                            Logging.Write(Colors.Red, "Failed to initialize combat routines: {0}", ex.Message);
                            Logging.WriteException(ex);
                        }
                    }))
                        return;

                    if (startupToken.IsCancellationRequested || _isClosing)
                        return;

                    if (omInitialized)
                    {
                        // Load additional bots from Bots folder (external/custom bots)
                        try
                        {
                            string botsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Bots");
                            if (Directory.Exists(botsPath))
                            {
                                BotManager.Instance.LoadBots(botsPath);
                            }
                        }
                        catch (Exception ex)
                        {
                            Logging.WriteException(ex);
                        }

                        if (startupToken.IsCancellationRequested || _isClosing)
                            return;

                        // Initialize plugins (compile and load from Plugins folder)
                        try
                        {
                            Logging.Write("Initializing Plugins...");
                            
                            // Pre-load System.Drawing.Common for plugin compilation
                            try
                            {
                                // Force load System.Drawing.Common into AppDomain
                                var _ = System.Drawing.Font.FromHdc(IntPtr.Zero);
                            }
                            catch { /* Ignore, just ensure assembly is loaded */ }
                            
                            // Load previously enabled plugins from CharacterSettings
                            var enabledPlugins = CharacterSettings.Instance.EnabledPlugins ?? new string[0];
                            Styx.Plugins.PluginManager.Initialize(enabledPlugins);
                        }
                        catch (Exception ex)
                        {
                            Logging.Write(Colors.Red, "Failed to initialize plugins: {0}", ex.Message);
                            Logging.WriteException(ex);
                        }

                        if (startupToken.IsCancellationRequested || _isClosing)
                            return;

                        Dispatcher.Invoke(() =>
                        {
                            // The window may already be closing: Window_Closing pumps this
                            // dispatcher queue while it waits for the startup task, so this
                            // callback can run during teardown.  Do not touch the UI, restart
                            // the info timer or auto-start (StartBot is also guarded) then.
                            if (_isClosing)
                                return;

                            // Populate bot selector with all loaded bots (built-in + external)
                            cmbBotSelector.Items.Clear();
                            foreach (var bot in BotManager.Instance.Bots)
                            {
                                cmbBotSelector.Items.Add(bot.Key);
                            }

                            // Restore last selected bot (HB 4.3.4 pattern)
                            if (cmbBotSelector.Items.Count > 0)
                            {
                                int selectedIndex = CharacterSettings.Instance.SelectedBotIndex;
                                if (selectedIndex < 0 || selectedIndex >= cmbBotSelector.Items.Count)
                                {
                                    // Invalid index, reset to 0
                                    CharacterSettings.Instance.SelectedBotIndex = 0;
                                    selectedIndex = 0;
                                }
                                cmbBotSelector.SelectedIndex = selectedIndex;
                            }

                            ToggleButtons(true);
                            SetStatus("CopilotBuddy Startup Complete");
                            _infoTimer.Start();

                            // Auto-relogin: start the monitor now that we know which client we
                            // are attached to. Start() is a no-op when the option is disabled.
                            ReloginManager.Start(_selectedWoWProc ?? ObjectManager.WoWProcess?.Id ?? 0);

                            // AfterInitOnAuthSuccess equivalent for HBRelog integration.
                            // Mirrors Honorbuddy 4.3.4 MainWindow.xaml.cs:419-437 + Start():847-866.
                            // CommandLine.AutoLoadProfile / AutoStartBotName are parsed in
                            // Styx/Helpers/CommandLine.cs but were never consumed prior to this.
                            ApplyAutoStartConfig();
                        });
                    }
                    else
                    {
                        Logging.WriteQuiet(Colors.Red, "Failed to initialize ObjectManager");
                        Dispatcher.Invoke(() => { if (!_isClosing) SetStatus("Initialization failed"); });
                    }
                }
                catch (StartupInitializationException ex)
                {
                    Exception inner = ex.InnerException ?? ex;
                    Logging.Write(Colors.Red, "Startup initialization failed: {0}", inner.Message);
                    Logging.WriteException(inner);
                    Dispatcher.Invoke(() =>
                    {
                        if (_isClosing)
                            return;
                        SetStatus("Initialization failed");
                        System.Windows.MessageBox.Show(
                            $"Startup initialization failed!\n\nError: {inner.Message}",
                            "CopilotBuddy - Error",
                            MessageBoxButton.OK,
                            MessageBoxImage.Error);
                    });
                }
                catch (Exception ex)
                {
                    Logging.WriteException(ex);
                    Dispatcher.Invoke(() =>
                    {
                        if (_isClosing)
                            return;
                        SetStatus("Error");
                        System.Windows.MessageBox.Show(
                            $"Injection failed!\n\nError: {ex.Message}",
                            "CopilotBuddy - Error",
                            MessageBoxButton.OK,
                            MessageBoxImage.Error);
                    });
                }
            });
        }

        /// <summary>
        /// Finds available WoW processes, handles auto-attach or process selection.
        /// Ported from HB 4.3.4 MainWindow.FindAndAttachToWoW() with 6.2.3 improvements.
        /// 
        /// Logic:
        ///   1. Check /pid= command line arg for explicit process selection
        ///   2. Find all Wow.exe processes matching build 12340
        ///   3. Filter: logged in + not claimed by another CopilotBuddy (via mutex)
        ///   4. If 0 available: show error
        ///   5. If 1 available: auto-attach
        ///   6. If 2+: show ProcessSelectorWindow
        ///   7. Attach to selected process
        /// </summary>
        private bool FindAndAttachToWoW(CancellationToken cancellationToken = default, Action? onAttached = null)
        {
            // Cancelled while the user was closing the window: never start an attach.
            if (cancellationToken.IsCancellationRequested || _isClosing)
            {
                Logging.WriteDebug("Attach skipped: the application is closing.");
                return false;
            }

            Logging.Write("Searching for WoW process...");

            // Step 1: Check for /pid= or -pid= command line argument
            int? explicitPid = CommandLine.ParseProcessId();
            if (explicitPid == 0)
            {
                Logging.Write("Invalid -pid option: supply a positive process ID.");
                Dispatcher.Invoke(() => { if (!_isClosing) SetStatus("Invalid process ID"); });
                return false;
            }

            string? explicitCharacter = CommandLine.ParseCharacterName();
            if (explicitCharacter != null && explicitCharacter.Length == 0)
            {
                Logging.Write("Invalid -character option: supply a single nonempty character name.");
                Dispatcher.Invoke(() => { if (!_isClosing) SetStatus("Invalid character name"); });
                return false;
            }

            _selectedWoWProc = null;

            if (!explicitPid.HasValue && explicitCharacter != null)
            {
                var discovered = WoWProcessDiscovery.EnumerateLoggedInProcesses();
                var claimedMutexes = new Dictionary<int, Mutex>();
                try
                {
                    var match = WoWProcessDiscovery.SelectByCharacterName(
                        discovered,
                        explicitCharacter,
                        procId =>
                        {
                            var mutex = ProcessMutex.Create(procId, out bool createdNew);
                            if (!createdNew)
                            {
                                mutex.Close();
                                return true;
                            }

                            claimedMutexes[procId] = mutex;
                            return false;
                        });

                    if (match.Status == CharacterMatchStatus.NotFound)
                    {
                        string availableList = discovered.Count > 0
                            ? string.Join(", ", discovered.Select(p => $"{p.DisplayName} (PID: {p.ProcessId})"))
                            : "none";
                        Logging.WriteQuiet(Colors.Red, "Character '{0}' was not found among logged-in WoW processes (found: {1}).", explicitCharacter, availableList);
                        Dispatcher.Invoke(() => { if (!_isClosing) SetStatus("Character not found"); });
                        return false;
                    }

                    if (match.Status == CharacterMatchStatus.AlreadyClaimed)
                    {
                        string claimedPids = string.Join(", ", match.Matches.Select(p => p.ProcessId));
                        Logging.WriteQuiet(Colors.Red, "Character '{0}' (PID: {1}) is already attached by another CopilotBuddy.", explicitCharacter, claimedPids);
                        Dispatcher.Invoke(() => { if (!_isClosing) SetStatus("Character in use"); });
                        return false;
                    }

                    if (match.Status == CharacterMatchStatus.Ambiguous)
                    {
                        string matchingPids = string.Join(", ", match.Matches.Select(p => p.ProcessId));
                        Logging.WriteQuiet(Colors.Red, "Multiple available WoW processes matched character '{0}' (PIDs: {1}).", explicitCharacter, matchingPids);
                        Dispatcher.Invoke(() => { if (!_isClosing) SetStatus("Ambiguous character"); });
                        return false;
                    }

                    _selectedWoWProc = match.ProcessId;
                    _processMutex = claimedMutexes[match.ProcessId];
                    claimedMutexes.Remove(match.ProcessId);
                }
                finally
                {
                    foreach (var mutex in claimedMutexes.Values)
                        mutex.Close();
                }
            }
            else
            {
                var candidates = new List<int>();

                if (!explicitPid.HasValue)
                {
                    foreach (var proc in WoWProcessDiscovery.EnumerateLoggedInProcesses())
                        candidates.Add(proc.ProcessId);
                }
                else
                {
                    int pid = explicitPid.Value;
                    try
                    {
                        using var proc = Process.GetProcessById(pid);
                        if (WoWProcessDiscovery.IsSupportedProcess(proc))
                            candidates.Add(pid);
                    }
                    catch
                    {
                        Logging.Write(Colors.Red, "Process with PID {0} not found or inaccessible.", pid);
                    }
                }

                if (candidates.Count == 0)
                {
                    Logging.WriteQuiet(Colors.Red, "WoW.exe not found! Please launch WoW 3.3.5a first.");
                    Dispatcher.Invoke(() => SetStatus("WoW not found"));
                    return false;
                }

                var available = new List<KeyValuePair<int, Mutex>>();
                foreach (var pid in candidates)
                {
                    try
                    {
                        using var tempMemory = new Memory(pid);
                        bool isLoggedIn = tempMemory.Read<byte>(Styx.Offsets.GlobalOffsets.InGame) != 0;
                        if (!isLoggedIn)
                            continue;

                        var mutex = ProcessMutex.Create(pid, out bool createdNew);
                        if (!createdNew)
                        {
                            mutex.Close();
                            continue;
                        }

                        available.Add(new KeyValuePair<int, Mutex>(pid, mutex));
                    }
                    catch { /* Process exited or memory read failed */ }
                }

                if (available.Count == 0)
                {
                    Logging.WriteQuiet(Colors.Red, "No available WoW processes. They may not be logged in or already attached by another CopilotBuddy.");
                    Dispatcher.Invoke(() => SetStatus("No available WoW"));
                    return false;
                }

                if (available.Count == 1)
                {
                    _selectedWoWProc = available[0].Key;
                    _processMutex = available[0].Value;
                }
                else
                {
                    foreach (var kvp in available)
                        kvp.Value.Close();

                    _selectedWoWProc = null;
                    ProcessSelectorWindow.ProcessEntry? selectedEntry = null;

                    Dispatcher.Invoke(() =>
                    {
                        var psw = new ProcessSelectorWindow { Owner = this };
                        if (psw.ShowDialog() == true && psw.Entry != null)
                        {
                            selectedEntry = psw.Entry;
                            _selectedWoWProc = psw.Entry.ProcessId;
                        }
                        else
                        {
                            _selectedWoWProc = 0;
                        }
                    });

                    if (_selectedWoWProc == null || _selectedWoWProc == 0)
                    {
                        Dispatcher.Invoke(() =>
                        {
                            SetStatus("Cancelled");
                            Close();
                        });
                        return false;
                    }

                    _processMutex = selectedEntry!.Mutex;
                }
            }

            // Step 4: Attach to selected process
            int wowPid = _selectedWoWProc.Value;
            Logging.Write(Colors.Green, "Please wait a few seconds while CopilotBuddy initializes.");
            Logging.WriteDebug("Using WoW with process ID {0}", wowPid);
            Logging.WriteDebug("Platform: {0}", Environment.Is64BitProcess ? "x64" : "x86");
            Logging.WriteDebug("Executable Path: {0}", AppDomain.CurrentDomain.BaseDirectory);

            Exception? attachedError = null;
            bool published;
            try
            {
                var memory = new Memory(wowPid);

                // Verify still logged in before committing
                if (memory.Read<byte>(Styx.Offsets.GlobalOffsets.InGame) == 0)
                {
                    memory.Dispose();
                    try { _processMutex?.Dispose(); } catch { }
                    _processMutex = null;
                    Logging.Write(Colors.Red, "Process ID {0} is not logged in game!", wowPid);
                    Dispatcher.Invoke(() => SetStatus("Not logged in"));
                    return false;
                }

                if (explicitCharacter != null)
                {
                    string actualCharacter = (memory.ReadString(Styx.Offsets.GlobalOffsets.PlayerName) ?? string.Empty).Trim();
                    if (!string.Equals(actualCharacter, explicitCharacter, StringComparison.OrdinalIgnoreCase))
                    {
                        memory.Dispose();
                        try { _processMutex?.Dispose(); } catch { }
                        _processMutex = null;
                        Logging.Write(Colors.Red, "Process ID {0} is logged in as '{1}', expected '{2}'.", wowPid, actualCharacter, explicitCharacter);
                        Dispatcher.Invoke(() => { if (!_isClosing) SetStatus("Character mismatch"); });
                        return false;
                    }
                }

                // Coordinate startup ObjectManager.Initialize, _memory/_executor publication,
                // and attachment-dependent startup work (ObjectManager.Me, LoadSettings,
                // RoutineManager.Init) under AttachmentSync so Window_Closing teardown cannot
                // run ObjectManager.Shutdown() while startup still owns the attachment.
                published = ReloginManager.TryPublishStartupAttachment(
                    memory,
                    () => cancellationToken.IsCancellationRequested || _isClosing,
                    () =>
                    {
                        // HB 6.2.3: Initialize hotkeys against the WoW window handle so that
                        // hotkeys activate when WoW is in the foreground, not CopilotBuddy.
                        HotkeysManager.Initialize(ObjectManager.WoWProcess!.MainWindowHandle);
                        HotkeysManager.Register("Core_BringBotToForeground", Keys.F7, Styx.Common.ModifierKeys.Shift, BringBotToForeground);

                        _memory = memory;
                        _executor = ObjectManager.Executor;

                        if (cancellationToken.IsCancellationRequested || _isClosing)
                            return;

                        if (onAttached != null)
                        {
                            try
                            {
                                onAttached();
                            }
                            catch (Exception ex)
                            {
                                attachedError = ex;
                            }
                        }
                    });
            }
            catch (Exception ex)
            {
                Logging.Write(Colors.Red, "Error attaching to WoW! - {0}", ex.Message);
                Logging.WriteException(ex);
                Dispatcher.Invoke(() => { if (!_isClosing) SetStatus("Attach failed"); });
                return false;
            }

            // Route post-publish callback errors to Window_Loaded's startup initialization
            // failure handler instead of the attach-failure or injection-failure handlers.
            if (attachedError != null)
                throw new StartupInitializationException(attachedError);

            if (!published)
            {
                Logging.WriteDebug("Attach aborted: the application is closing.");
                return false;
            }

            return true;
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // Re-entrancy guard: WaitForStartupToStop() pumps the dispatcher queue below, so
            // a queued Close()/SetStatus from the startup thread can re-enter this handler.
            if (_closingHandled)
                return;
            _closingHandled = true;

            // Cancel the Window_Loaded startup work first. An attach that has not reached
            // its last checkpoint aborts (and disposes its Memory) instead of publishing an
            // EndScene hook after teardown has begun.
            _isClosing = true;
            try { _startupCts.Cancel(); } catch { /* already disposed */ }

            // Auto-relogin first: retiring the monitor bumps the generation, so any attach or
            // relaunch it still has in flight aborts before it can publish a hook or a pid.
            // Stop() is bounded, and the generation check inside TryAttachAndHook is what
            // covers work that outlives the join. Doing it here — not after
            // ObjectManager.Shutdown() — keeps it from touching the client during teardown.
            try
            {
                ReloginManager.BeginShutdown();
                ReloginManager.Stop();
                ReloginManager.ResumeBot -= ReloginManager_ResumeBot;
            }
            catch (Exception ex)
            {
                Logging.WriteDebug("[Relogin] Monitor shutdown failed: {0}", ex.Message);
            }

            // HB 6.2.3/Legion pattern: close all auxiliary windows first.
            foreach (Window window in System.Windows.Application.Current.Windows.Cast<Window>().ToList())
            {
                if (!ReferenceEquals(window, this))
                    window.Close();
            }

            // Stop bot and wait for worker shutdown before process teardown.
            if (TreeRoot.State != TreeRootState.Stopped)
            {
                TreeRoot.Stop("Main window is closing");
                if (!WaitForTreeRootStop(5000))
                    Logging.Write("Bot thread hung during window close");
            }

            try { SquadOverlay.Detach(); } catch { }

            // Disable all plugins so overlay/hotkeys and plugin-owned resources are released.
            // IsTearingDown keeps these cleanup-disables from wiping the saved EnabledPlugins list.
            Styx.Plugins.PluginManager.IsTearingDown = true;
            foreach (var pluginContainer in Styx.Plugins.PluginManager.Plugins)
            {
                pluginContainer.Enabled = false;
            }

            // Bounded wait for the startup task. It must complete BEFORE ObjectManager.Shutdown():
            // if the attach already got past its last checkpoint it publishes the executor, and
            // Shutdown has to run afterwards to restore EndScene deterministically.
            WaitForStartupToStop(5000);

            // The startup callback above was retired by the wait.  Re-check the worker:
            // a callback that slipped past the _isClosing guard just before it was set
            // could have started TreeRoot while the stop above was already running.
            if (TreeRoot.State != TreeRootState.Stopped)
            {
                Logging.Write("A worker was still running after startup shutdown; stopping it again.");
                TreeRoot.Stop("Main window is closing");
                if (!WaitForTreeRootStop(5000))
                    Logging.Write("Bot thread hung during the second stop attempt");
            }

            // Second plugin pass.  The startup task calls PluginManager.Initialize(...) after
            // attaching, so a startup that completed inside the wait above can have published
            // plugin containers after the first pass disabled them; those would keep running
            // their overlay/hotkeys through ObjectManager.Shutdown().  Best effort only: if
            // startup is still running past the timeout, the cancellation token and the
            // _isClosing guards are what stop it, not this loop.  Wrapped because the startup
            // thread may be replacing the collection while we enumerate it.
            try
            {
                Styx.Plugins.PluginManager.IsTearingDown = true;
                foreach (var pluginContainer in Styx.Plugins.PluginManager.Plugins)
                {
                    pluginContainer.Enabled = false;
                }
            }
            catch (Exception ex)
            {
                Logging.WriteDebug("Second plugin disable pass failed: {0}", ex.Message);
            }

            // Persist window geometry FIRST so that SaveSettings() below
            // already writes the correct coordinates to UISettings.xml.
            // Use RestoreBounds so we always capture the Normal-state rect
            // even when the window is currently maximized.
            try
            {
                // Always use RestoreBounds to get the Normal-state rect,
                // even if currently maximized — avoids saving the -8 maximized offset.
                Rect bounds = this.RestoreBounds;
                if (bounds.IsEmpty || double.IsNaN(bounds.X))
                    bounds = new Rect(this.Left, this.Top, this.Width, this.Height);

                if (!bounds.IsEmpty && !double.IsNaN(bounds.X) && bounds.X >= 0 && bounds.Y >= 0)
                {
                    UISettings.Instance.MainWindowLocationX = (int)bounds.X;
                    UISettings.Instance.MainWindowLocationY = (int)bounds.Y;
                    UISettings.Instance.MainWindowWidth     = (int)bounds.Width;
                    UISettings.Instance.MainWindowHeight    = (int)bounds.Height;
                }
                UISettings.Instance.MainWindowState = this.WindowState;
                UISettings.Instance.Save();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[UISettings] Failed to save window geometry: " + ex.Message);
            }

            // Save all other per-character settings (HB 4.3.4 pattern) BEFORE the teardown
            // below: SaveSettings() returns early once ObjectManager.Wow is null, so saving
            // afterwards would silently drop CharacterSettings/StyxSettings/LevelbotSettings.
            // UISettings is already flushed above with the correct geometry.
            SaveSettings();

            // Deterministic teardown: restore the EndScene hook and close the game's
            // process/thread handles here, serialized with any in-flight attach while
            // pumping dispatcher messages (and falling back to a foreground teardown owner
            // thread that holds _processMutex until cleanup completes).
            bool shutdownCompleted = false;
            try
            {
                shutdownCompleted = ReloginManager.ShutdownAttachmentForClosing(
                    ref _processMutex,
                    () => Dispatcher.Invoke(() => { }, DispatcherPriority.Background));
            }
            catch (Exception ex)
            {
                Logging.Write("Shutdown cleanup failed: {0}", ex.Message);
            }

            if (shutdownCompleted)
            {
                // A failed recovery may still own a replacement claim. Keep it, like the UI's
                // claim below, until the attachment has been shut down.
                try
                {
                    ReloginManager.ReleaseDetachedClaim();
                }
                catch { /* Keep the claim if attachment teardown did not complete. */ }

                // Release process mutex so another CopilotBuddy can claim this WoW
                try
                {
                    _processMutex?.Dispose();
                    _processMutex = null;
                }
                catch { /* Mutex may already be released */ }
            }

            // Cleanup
            Logging.OnLogMessage -= OnLogMessage;
            BotEvents.OnBotStarted -= BotEvents_OnBotStarted;
            BotEvents.OnBotStopped -= BotEvents_OnBotStopped;
            _infoTimer?.Stop();
        }

        /// <summary>
        /// Waits (bounded) for the Window_Loaded startup task to finish, while continuing to
        /// pump the dispatcher queue: the startup thread calls Dispatcher.Invoke, so blocking
        /// this thread with Wait()/Join() would deadlock until the timeout expired.
        /// </summary>
        private void WaitForStartupToStop(int timeoutMs)
        {
            Task? startup = _startupTask;
            if (startup == null || startup.IsCompleted)
                return;

            var sw = Stopwatch.StartNew();
            while (!startup.IsCompleted && sw.ElapsedMilliseconds < timeoutMs)
            {
                // DispatcherPriority.Background processes everything queued at Background and
                // above, which includes the startup thread's pending Dispatcher.Invoke calls.
                Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Thread.Sleep(10);
            }

            if (!startup.IsCompleted)
                Logging.Write("Startup thread did not finish within {0} ms; continuing shutdown.", timeoutMs);
        }

        /// <summary>How long a relaunched client may take to become usable after the world loads.</summary>
        private const int ReadyTimeoutSeconds = 30;

        /// <summary>
        /// Waits until the attached client can actually host the bot: the object manager has a
        /// valid local player and the world is entered. Yields to the dispatcher between
        /// polls (this is called on the UI thread) instead of blocking it, and abandons the
        /// wait as soon as the window closes or the recovery run is retired.
        /// </summary>
        private async Task<bool> WaitForClientReadyAsync(ReloginResumeToken token)
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(ReadyTimeoutSeconds))
            {
                if (_isClosing || !_resumeBotAfterRelogin || !ReloginManager.IsCurrentResume(token))
                    return false;

                bool localPlayerUpdated = false;
                try { localPlayerUpdated = ObjectManager.UpdateAndCheckLocalPlayer(); } catch { /* still loading */ }

                if (localPlayerUpdated && ObjectManager.Me != null && ObjectManager.Me.BaseAddress != 0U && StyxWoW.IsInWorld)
                    return true;

                await Task.Delay(500);
            }

            return false;
        }

        internal static bool ShouldSkipResumeForLiveBot(TreeRootState treeRootState, bool sameProcessId) =>
            sameProcessId &&
            treeRootState != TreeRootState.Stopped &&
            treeRootState != TreeRootState.Stopping;

        private static bool WaitForTreeRootStop(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (TreeRoot.State == TreeRootState.Stopped)
                    return true;

                Thread.Sleep(50);
            }

            return TreeRoot.State == TreeRootState.Stopped;
        }

        #endregion

        #region Logging

        private void OnLogMessage(ReadOnlyCollection<Logging.LogMessage> messages)
        {
            if (Thread.CurrentThread != Dispatcher.Thread)
            {
                // DispatcherPriority.Background ensures input events (clicks, keyboard)
                // at DispatcherPriority.Input are processed before log rendering.
                // Without this, heavy navigation debug logging starves the UI thread.
                Dispatcher.BeginInvoke(DispatcherPriority.Background,
                    new Logging.LogMessageDelegate(OnLogMessage), messages);
                return;
            }

            // Clear if too many lines
            if (_logCount >= MaxLogLines)
            {
                _logParagraph.Inlines.Clear();
                _logCount = 0;
            }

            foreach (var message in messages)
            {
                // Filter by log level - only show messages at or below current LoggingLevel
                if (message.Level > Logging.LoggingLevel)
                    continue;

                // Create colored run
                var brush = new SolidColorBrush(message.Color);
                brush.Freeze();

                var run = new Run(message.ToString() + Environment.NewLine)
                {
                    Foreground = brush,
                    FontFamily = _logFont
                };

                _logParagraph.Inlines.Add(run);
                _logCount++;
            }

            // Auto-scroll to end
            scrollLog.ScrollToEnd();
        }

        #endregion

        #region Info Panel

        private void UpdateInfoPanel()
        {
            // HB 4.3.4 pattern: always display current values; no IsMeasuring gate.
            // Values start at 0 and accumulate once the bot starts.
            var sb = new System.Text.StringBuilder();

            sb.AppendLine($"XP/HR: {GameStats.XPPerHour:F0}");
            sb.AppendLine($"Kills: {GameStats.MobsKilled} ({GameStats.MobsPerHour:F0}/hr)");
            sb.AppendLine($"Deaths: {GameStats.Deaths} ({GameStats.DeathsPerHour:F0}/hr)");
            sb.AppendLine($"Loots: {GameStats.Loots} ({GameStats.LootsPerHour:F0}/hr)");
            sb.AppendLine($"Honor Gained: {GameStats.HonorGained} ({GameStats.HonorPerHour:F0}/hr)");
            sb.AppendLine($"BGs Won: {GameStats.BGsWon} Lost: {GameStats.BGsLost} Total: {GameStats.BGsCompleted} ({GameStats.BGsPerHour:F0}/hr)");

            // TTL only meaningful below max level (80 in WotLK 3.3.5a)
            var me = ObjectManager.Me;
            if (me != null && me.Level < 80 && GameStats.TimeToLevel > TimeSpan.Zero)
            {
                var ttl = GameStats.TimeToLevel;
                sb.AppendLine($"Time to Level: {(int)ttl.TotalHours} hour(s) {ttl.Minutes:00} minute(s) {ttl.Seconds:00} second(s)");
            }

            // Goal text — polled every second like HB 4.3.4
            var goalText = TreeRoot.GoalText;
            if (!string.IsNullOrEmpty(goalText))
            {
                sb.AppendLine();
                sb.AppendLine($"Goal: {goalText}");
            }

            tbInfoBlock.Text = sb.ToString();
            tbInfoBlock.TextWrapping = System.Windows.TextWrapping.Wrap;
        }

        #endregion

        #region UI Helpers

        private void ToggleButtons(bool enabled)
        {
            btnLoadProfile.IsEnabled = enabled;
            btnStart.IsEnabled = enabled;
            btnSettings.IsEnabled = enabled;
            cmbBotSelector.IsEnabled = enabled;
            btnBotConfig.IsEnabled = enabled;
            btnClassConfig.IsEnabled = enabled;
            btnDevTools.IsEnabled = enabled;
            btnPlugins.IsEnabled = enabled;
            EnhancedMode.IsEnabled = enabled;
        }

        private void SetStatus(string status)
        {
            lblActivityText.Content = status;
        }

        #endregion

        #region Bot Control

        /// <summary>
        /// AfterInitOnAuthSuccess equivalent for CopilotBuddy.
        /// Mirrors Honorbuddy 4.3.4 MainWindow.xaml.cs:419-437 (AfterInitOnAuthSuccess)
        /// and Start():847-866. Consumes command-line arguments forwarded by HBRelog
        /// (and any other external launcher) — loads the profile first, then selects
        /// the requested botbase, then auto-starts the bot.
        ///
        /// Command-line contract (see Styx/Helpers/CommandLine.cs):
        ///   /loadprofile=&lt;absolute path&gt;   — load this profile before starting
        ///   /botname=&lt;name fragment&gt;       — substring-match a BotBase key, case-insensitive
        ///   /autostart                       — start the bot without waiting for user click
        ///
        /// If none of these are present this method is a no-op and the user has to
        /// pick the botbase/profile/Start manually.
        /// </summary>
        private void ApplyAutoStartConfig()
        {
            try
            {
                if (SquadSettings.Instance.ApplyCliOverrides())
                {
                    try { SquadSettings.Instance.Save(); }
                    catch (Exception ex) { Logging.Write("[PartyGrind] CLI overrides could not be saved: {0}", ex.Message); }
                    Logging.Write("[PartyGrind] Applied CLI flags: Role={0}, Coordinator={1}, Team={2}, Port={3}",
                        SquadSettings.Instance.Role,
                        SquadSettings.Instance.IsCoordinator,
                        SquadSettings.Instance.TeamId,
                        SquadSettings.Instance.IpcPort);
                }

                string autoLoadProfile = CommandLine.AutoLoadProfile;
                string autoStartBot = CommandLine.AutoStartBotName;

                // Step 1 — load profile. Mirrors 4.3.4 AfterInitOnAuthSuccess:428-431.
                if (!string.IsNullOrEmpty(autoLoadProfile))
                {
                    Logging.Write("Auto-load profile from /loadprofile: {0}", autoLoadProfile);
                    try
                    {
                        ProfileManager.LoadNew(autoLoadProfile);
                        Logging.Write("Profile loaded: {0}", System.IO.Path.GetFileName(autoLoadProfile));
                    }
                    catch (Exception ex)
                    {
                        Logging.Write(Colors.Red, "Failed to auto-load profile '{0}': {1}", autoLoadProfile, ex.Message);
                        Logging.WriteException(ex);
                    }
                }

                // Step 2 — select botbase. Mirrors 4.3.4 MainWindow.xaml.cs:851-859 exactly:
                // substring match on bot.Name (which is the dictionary key). Honorbuddy "start
                // legion" method_18:819-836 uses strict OrdinalIgnoreCase equality on bot.Name.
                // We follow 4.3.4 since it's the version HBRelog was built for.
                //
                // IMPORTANT: bot.Name in CopilotBuddy is the *display* name (QuestBot class returns
                // "Questing", LevelBot returns "Grind", DiscoBot returns "Party Bot"). In HBRelog's
                // BotBase field you must type the bot.Name value, NOT the class name.
                // So /botname=Questing (not /botname=QuestBot) selects the questing bot.
                if (!string.IsNullOrEmpty(autoStartBot))
                {
                    string needle = autoStartBot.ToLowerInvariant();
                    var exact = BotManager.Instance.Bots
                        .FirstOrDefault(b => string.Equals(b.Key, autoStartBot, StringComparison.OrdinalIgnoreCase));
                    var match = exact.Value != null
                        ? exact
                        : BotManager.Instance.Bots
                            .FirstOrDefault(b => b.Key != null && b.Key.ToLowerInvariant().Contains(needle));
                    if (match.Value != null)
                    {
                        Logging.Write("Auto-select botbase from /botname: {0}", match.Key);
                        BotManager.Instance.SetCurrent(match.Value);
                        // Sync the combobox so the UI matches what HBRelog requested; mirrors
                        // cmbBotSelector.SelectedItem = value at 4.3.4 Start():856.
                        if (cmbBotSelector.Items.Contains(match.Key))
                            cmbBotSelector.SelectedItem = match.Key;
                        else
                            CharacterSettings.Instance.SelectedBotIndex = 0;
                    }
                    else
                    {
                        Logging.Write(Colors.Red, "/botname='{0}' did not match any loaded bot base (available: {1})",
                            autoStartBot, string.Join(", ", BotManager.Instance.Bots.Keys));
                    }
                }

                // Step 3 — auto-start. Mirrors 4.3.4 AfterInitOnAuthSuccess:432-435.
                // We treat *any* auto-config (loadprofile or botname) or explicit -autostart as auto-start.
                bool shouldAutoStart = !string.IsNullOrEmpty(autoLoadProfile)
                    || !string.IsNullOrEmpty(autoStartBot)
                    || CommandLine.Arguments.IsTrue("autostart");
                if (shouldAutoStart)
                    StartBot();
            }
            catch (Exception ex)
            {
                Logging.Write(Colors.Red, "ApplyAutoStartConfig failed: {0}", ex.Message);
                Logging.WriteException(ex);
            }
        }

        private void StartBot()
        {
            // Never create a worker while the window is closing: teardown has already
            // stopped TreeRoot and is about to dispose the executor/hook, so anything
            // started here would be left running against a half-torn-down process.
            if (_isClosing)
            {
                Logging.WriteDebug("StartBot ignored: the application is closing.");
                return;
            }

            if (_isRunning) return;

            // Auto-relogin: a manual start re-arms the retry budget after a give-up.
            ReloginManager.OnBotStarted();

            if (BotManager.Current == null)
            {
                Logging.Write(Colors.Red, "No bot selected!");
                return;
            }

            // Save settings before starting bot (HB 4.3.4 pattern)
            SaveSettings();

            _resumeBotAfterRelogin = true;
            btnCancelReloginResume.Visibility = Visibility.Collapsed;
            _isRunning = true;
            btnStart.Visibility = Visibility.Hidden;
            btnStopGroup.Visibility = Visibility.Visible;
            btnLoadProfile.IsEnabled = false;
            cmbBotSelector.IsEnabled = false;
            btnSettings.IsEnabled = false;

            try
            {
                Logging.Write("Starting the bot.");
                Logging.Write("Currently Using BotBase : {0}", BotManager.Current.Name);
                if (ObjectManager.Me != null)
                {
                    Logging.Write("Character is a level {0} {1} {2}",
                        ObjectManager.Me.Level,
                        ObjectManager.Me.Race,
                        ObjectManager.Me.Class);
                    Task.Run(() =>
                    {
                        Logging.Write("Current zone is {0}", ObjectManager.Me.RealZoneText);
                    });
                }
                TreeRoot.Start();
                _runningWorkerProcessId = TreeRoot.State != TreeRootState.Stopped
                    ? (_selectedWoWProc ?? ObjectManager.WoWProcess?.Id)
                    : null;
                SetStatus("Running...");
            }
            catch (HonorbuddyUnableToStartException ex)
            {
                Logging.Write(Colors.Red, ex.Message);
                Logging.WriteException(ex);
                StopBot();
            }
            catch (UserException ex)
            {
                Logging.Write(Colors.Red, ex.Message);
                Logging.WriteException(ex);
                StopBot();
            }
            catch (Exception ex)
            {
                Logging.Write(Colors.Red, ex.Message);
                Logging.WriteException(ex);
                StopBot();
            }
        }

        private void StopBot()
        {
            // Cancel even if an automatic shutdown already marked the bot stopped.
            // Leave the monitor enabled for subsequent manual starts.
            _resumeBotAfterRelogin = false;
            btnCancelReloginResume.Visibility = Visibility.Collapsed;
            if (!_isRunning) return;

            _isRunning = false;
            btnStart.Visibility = Visibility.Visible;
            btnStopGroup.Visibility = Visibility.Hidden;
            // Re-enable all controls that StartBot() disabled. Mirrors BotEvents_OnBotStopped
            // so the UI unlocks even when the worker thread never started (e.g. no profile loaded).
            btnLoadProfile.IsEnabled = true;
            cmbBotSelector.IsEnabled = true;
            btnSettings.IsEnabled = true;
            btnBotConfig.IsEnabled = true;
            btnClassConfig.IsEnabled = true;
            SetStatus("Stopping...");

            Logging.Write("Stopping the bot!");
            TreeRoot.Stop();
        }

        #endregion

        #region Button Click Handlers

        private void btnStart_Click(object sender, RoutedEventArgs e)
        {
            StartBot();
        }

        private void btnCancelReloginResume_Click(object sender, RoutedEventArgs e)
        {
            _resumeBotAfterRelogin = false;
            btnCancelReloginResume.Visibility = Visibility.Collapsed;
            Logging.Write("[Relogin] Automatic resume cancelled by the user; client monitoring remains enabled.");
        }

        private void btnStop_Click(object sender, RoutedEventArgs e)
        {
            StopBot();
        }

        private void BringBotToForeground(Hotkey _)
        {
            if (Dispatcher.Thread != Thread.CurrentThread)
            {
                Dispatcher.Invoke(() => BringBotToForeground(_));
                return;
            }
            if (Visibility == Visibility.Hidden)
                Visibility = Visibility.Visible;
            Activate();
        }

        private void btnStopArrow_Click(object sender, RoutedEventArgs e)
        {
            if (btnStopArrow.ContextMenu != null)
            {
                btnStopArrow.ContextMenu.PlacementTarget = btnStopArrow;
                btnStopArrow.ContextMenu.IsOpen = true;
            }
        }

        private void btnPause_Click(object sender, RoutedEventArgs e)
        {
            var item = (System.Windows.Controls.MenuItem)sender;
            if (TreeRoot.IsPaused)
            {
                item.Header = "Pause";
                TreeRoot.Resume();
                SetStatus("Running...");
            }
            else
            {
                item.Header = "Resume";
                TreeRoot.Pause();
                SetStatus("Paused");
            }
        }

        private void BotEvents_OnBotStopped(EventArgs args)
        {
            if (Dispatcher.Thread != Thread.CurrentThread)
            {
                Dispatcher.BeginInvoke(new Action<EventArgs>(BotEvents_OnBotStopped), args);
                return;
            }

            _isRunning = false;
            btnStart.Visibility = Visibility.Visible;
            btnStopGroup.Visibility = Visibility.Hidden;
            // Reset Pause MenuItem header back to "Pause" (HB 6.2.3 method_36 pattern).
            if (btnStopArrow.ContextMenu?.Items[0] is System.Windows.Controls.MenuItem pauseItem)
                pauseItem.Header = "Pause";
            btnLoadProfile.IsEnabled = true;
            cmbBotSelector.IsEnabled = true;
            btnSettings.IsEnabled = true;
            RefreshCancelReloginResumeVisibility();
            SetStatus("CopilotBuddy Stopped");
        }

        private void RefreshCancelReloginResumeVisibility()
        {
            btnCancelReloginResume.Visibility = _resumeBotAfterRelogin && ReloginSettings.Instance.Enabled
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BotEvents_OnBotStarted(EventArgs args)
        {
            if (Dispatcher.Thread != Thread.CurrentThread)
            {
                Dispatcher.BeginInvoke(new Action<EventArgs>(BotEvents_OnBotStarted), args);
                return;
            }

            _isRunning = true;
            btnStart.Visibility = Visibility.Hidden;
            btnStopGroup.Visibility = Visibility.Visible;
            btnLoadProfile.IsEnabled = false;
            cmbBotSelector.IsEnabled = false;
            btnSettings.IsEnabled = false;
            SetStatus("Running...");
        }

        private void cmbBotSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (cmbBotSelector.SelectedItem == null) return;

            string? botName = cmbBotSelector.SelectedItem.ToString();
            if (botName != null && BotManager.Instance.Bots.TryGetValue(botName, out BotBase? bot) && bot != null)
            {
                BotManager.Instance.SetCurrent(bot);
                
                // Show Bot Config button — always visible when a bot is selected.
                // The handler checks ConfigurationForm at click time.
                btnBotConfig.Visibility = Visibility.Visible;
                
                // Update selected bot index (no immediate save - HB 4.3.4 pattern)
                CharacterSettings.Instance.SelectedBotIndex = cmbBotSelector.SelectedIndex;
            }
        }

        private void btnLoadProfile_Click(object sender, RoutedEventArgs e)
        {
            var openFileDialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Profile files (*.xml)|*.xml|All files (*.*)|*.*",
                Title = "Load Profile",
                InitialDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Default Profiles")
            };

            if (openFileDialog.ShowDialog() == true)
            {
                try
                {
                    ProfileManager.LoadNew(openFileDialog.FileName);
                    Logging.Write($"Profile loaded: {Path.GetFileName(openFileDialog.FileName)}");
                }
                catch (Exception ex)
                {
                    Logging.WriteException(ex);
                    System.Windows.MessageBox.Show(
                        $"Failed to load profile!\n\nError: {ex.Message}",
                        "CopilotBuddy - Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
        }

        private void btnSettings_Click(object sender, RoutedEventArgs e)
        {
            var settingsWindow = new SettingsWindow
            {
                Owner = this
            };
            settingsWindow.ShowDialog();
            if (!_isRunning && TreeRoot.State == TreeRootState.Stopped)
                RefreshCancelReloginResumeVisibility();
        }

        private void btnBotConfig_Click(object sender, RoutedEventArgs e)
        {
            if (BotManager.Current == null)
            {
                Logging.Write("No bot selected.");
                return;
            }

            var configWindow = BotManager.Current.ConfigurationWindow;
            if (configWindow != null)
            {
                configWindow.Owner = this;
                configWindow.ShowDialog();
                return;
            }

            var configForm = BotManager.Current.ConfigurationForm;
            if (configForm == null)
            {
                Logging.Write("[{0}] has no configuration window.", BotManager.Current.Name);
                return;
            }

            configForm.ShowDialog();
        }

        private void btnClassConfig_Click(object sender, RoutedEventArgs e)
        {
            // Open class/routine config
            var routine = Styx.Logic.Combat.RoutineManager.Current;
            if (routine != null && routine.WantButton)
            {
                try
                {
                    routine.OnButtonPress();
                }
                catch (Exception ex)
                {
                    Logging.WriteException(ex);
                    System.Windows.MessageBox.Show($"Error opening routine config: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            else
            {
                System.Windows.MessageBox.Show("No combat routine loaded or routine has no configuration.", "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void btnPlugins_Click(object sender, RoutedEventArgs e)
        {
            var pluginsWindow = new PluginsWindow
            {
                Owner = this
            };
            pluginsWindow.ShowDialog();
        }

        private void btnDevTools_Click(object sender, RoutedEventArgs e)
        {
            var devTools = new DeveloperToolsWindow();
            devTools.Owner = this;
            devTools.Show();
        }

        private void EnhancedMode_Checked(object sender, RoutedEventArgs e)
        {
            // Show all hidden buttons
            btnBotConfig.Visibility = Visibility.Visible;
            btnClassConfig.Visibility = Visibility.Visible;
            btnPlugins.Visibility = Visibility.Visible;
            btnDevTools.Visibility = Visibility.Visible;
            
            // Save setting
            UISettings.Instance.EnhancedMode = true;
            UISettings.Instance.Save();
        }

        private void EnhancedMode_Unchecked(object sender, RoutedEventArgs e)
        {
            // Hide optional buttons
            btnBotConfig.Visibility = Visibility.Hidden;
            btnClassConfig.Visibility = Visibility.Hidden;
            btnPlugins.Visibility = Visibility.Hidden;
            btnDevTools.Visibility = Visibility.Hidden;
            
            // Save setting
            UISettings.Instance.EnhancedMode = false;
            UISettings.Instance.Save();
        }

        #endregion

        #region Auto-Relogin

        /// <summary>
        /// Called by <see cref="ReloginManager"/> once a relogin attempt confirmed the
        /// in-world state (g_ClientConnectionState + a live LocalPlayer). At that point the
        /// bot restarts the same BotBase with the same profile — the profile comes from
        /// LevelbotSettings.LastUsedPath / CharacterSettings.LastUsedPath, which the bot
        /// remembers in memory whenever a profile is loaded (ProfileManager.LoadNew(path, true)),
        /// and TreeRoot.Start() reloads it before the worker thread starts.
        ///
        /// Runs on a ThreadPool thread (the monitor thread must not block on the dispatcher).
        /// </summary>
        private async void ReloginManager_ResumeBot(ReloginResumeToken token)
        {
            // The recovery token (generation + confirmed PID + unique recovery id) has to survive
            // both hops: the ThreadPool -> dispatcher hop below and every await that follows.
            // Retired or superseded recovery work must not adopt claims or start the bot.
            if (Dispatcher.Thread != Thread.CurrentThread)
            {
                Dispatcher.BeginInvoke(new Action<ReloginResumeToken>(ReloginManager_ResumeBot), token);
                return;
            }

            try
            {
                if (_isClosing)
                {
                    Logging.WriteDebug("[Relogin] Resume skipped: the application is closing.");
                    return;
                }

                if (!ReloginManager.IsCurrentResume(token))
                {
                    Logging.WriteDebug("[Relogin] Resume skipped: that recovery run was cancelled or superseded.");
                    return;
                }

                // Adopt the confirmed (possibly relaunched) client's claim for the UI.
                // TakeClaimedMutex(token) atomically validates the token before transferring
                // ownership; ReloginManager already tracks token.ProcessId, so do not overwrite it.
                int pid = token.ProcessId;
                if (pid > 0 && pid != _selectedWoWProc)
                {
                    Mutex? claimed = ReloginManager.TakeClaimedMutex(token);
                    if (claimed != null)
                    {
                        // Once transferred, the UI owns this claim for the attached client even
                        // if auto-resume is cancelled immediately afterward; never dispose it
                        // while the client remains attached.
                        try { _processMutex?.Dispose(); } catch { /* already released */ }
                        _processMutex = claimed;
                        _selectedWoWProc = pid;
                    }
                    else if (!ReloginManager.IsCurrentResume(token))
                    {
                        Logging.WriteDebug("[Relogin] Resume skipped: that recovery run was cancelled or superseded.");
                        return;
                    }
                    else
                    {
                        _selectedWoWProc = pid;
                    }

                    if (!ReloginManager.IsCurrentResume(token))
                    {
                        Logging.WriteDebug("[Relogin] Resume skipped: that recovery run was cancelled or superseded.");
                        return;
                    }
                }

                // A relaunched client has a new window: point the hotkeys at it without
                // blocking the UI dispatcher behind AttachmentSync during an in-progress attach.
                bool hotkeysUpdated = await TryUpdateAttachedHotkeysAsync(token);
                if (_isClosing || !ReloginManager.IsCurrentResume(token))
                {
                    Logging.WriteDebug("[Relogin] Resume skipped: that recovery run was cancelled or superseded.");
                    return;
                }

                if (!_resumeBotAfterRelogin)
                {
                    Logging.WriteDebug("[Relogin] Resume skipped: no automatic resume is pending.");
                    return;
                }

                // The client can still be finishing its loading screen when the in-world flag
                // flips. The bot cannot start from that state ("cannot be started while not
                // ingame"), so wait for the object manager to be usable first. The wait yields
                // to the dispatcher (this runs on the UI thread) instead of blocking it.
                if (!await WaitForClientReadyAsync(token))
                {
                    if (_isClosing || !_resumeBotAfterRelogin || !ReloginManager.IsCurrentResume(token))
                        Logging.WriteDebug("[Relogin] Resume skipped: that recovery run was cancelled or superseded.");
                    else
                        Logging.Write(Colors.Red, "[Relogin] Resume failed: the client did not become ready within {0}s; leaving the bot stopped.",
                            ReadyTimeoutSeconds);
                    return;
                }

                if (_isClosing || !_resumeBotAfterRelogin || !ReloginManager.IsCurrentResume(token))
                {
                    Logging.WriteDebug("[Relogin] Resume skipped: that recovery run was cancelled or superseded.");
                    return;
                }

                // If initial hotkey rebinding did not succeed (e.g. window handle or AttachmentSync
                // was not yet ready), retry once against the ready attachment; if it still fails,
                // leave the bot stopped with a specific diagnostic.
                if (!hotkeysUpdated)
                {
                    hotkeysUpdated = await TryUpdateAttachedHotkeysAsync(token);
                    if (_isClosing || !_resumeBotAfterRelogin || !ReloginManager.IsCurrentResume(token))
                    {
                        Logging.WriteDebug("[Relogin] Resume skipped: that recovery run was cancelled or superseded.");
                        return;
                    }
                    if (!hotkeysUpdated)
                    {
                        Logging.Write(Colors.Red, "[Relogin] Resume failed: could not rebind hotkeys to the attached client window (pid {0}); leaving the bot stopped.",
                            token.ProcessId);
                        return;
                    }
                }

                // Validate confirmed character/realm identity BEFORE loading per-character settings
                // or restoring the profile so a mismatched client cannot mutate settings or profile state.
                if (!ValidateConfirmedIdentity(token, ObjectManager.Me))
                    return;

                bool sameAttachedProcess = token.ProcessId > 0 && _runningWorkerProcessId == token.ProcessId;
                if (ShouldSkipResumeForLiveBot(TreeRoot.State, sameAttachedProcess))
                {
                    Logging.Write("[Relogin] Existing bot thread is still active on pid {0}; keeping current profile/settings and skipping duplicate start.",
                        token.ProcessId);
                    return;
                }

                if (TreeRoot.State != TreeRootState.Stopped)
                {
                    if (!WaitForTreeRootStop(5000))
                    {
                        Logging.Write(Colors.Red, "[Relogin] Resume skipped: the previous bot thread did not stop within 5s.");
                        return;
                    }
                    if (_isClosing || !_resumeBotAfterRelogin || !ReloginManager.IsCurrentResume(token))
                    {
                        Logging.WriteDebug("[Relogin] Resume cancelled while waiting for the previous bot thread to stop.");
                        return;
                    }
                }

                string lastProfile = LevelbotSettings.Instance.LastUsedPath ?? "";
                if (string.IsNullOrEmpty(lastProfile))
                    lastProfile = CharacterSettings.Instance.LastUsedPath ?? "";

                LoadSettings();
                LevelbotSettings.Instance.LastUsedPath = lastProfile;

                if (!string.IsNullOrEmpty(lastProfile) && File.Exists(lastProfile))
                {
                    ProfileManager.LoadNew(lastProfile);
                    Logging.Write("[Relogin] Resumed profile: {0}", Path.GetFileName(lastProfile));
                }
                else
                {
                    Logging.WriteDebug("[Relogin] No previous profile to restore ({0}).", lastProfile ?? "none");
                }

                if (BotManager.Current == null)
                {
                    Logging.Write(Colors.Red, "[Relogin] Cannot resume: no botbase is selected.");
                    return;
                }

                // Last gate: the profile load above is file I/O, so cancellation, token currency,
                // in-world state, and character identity are rechecked immediately before StartBot.
                if (_isClosing || !_resumeBotAfterRelogin || !ReloginManager.IsCurrentResume(token))
                {
                    Logging.WriteDebug("[Relogin] Resume cancelled before the bot was started.");
                    return;
                }

                bool localPlayerUpdated = false;
                try { localPlayerUpdated = ObjectManager.UpdateAndCheckLocalPlayer(); } catch { /* client lost */ }
                if (!localPlayerUpdated)
                {
                    Logging.Write(Colors.Red, "[Relogin] Resume failed: the client is no longer in the world; leaving the bot stopped.");
                    return;
                }

                if (!ValidateConfirmedIdentity(token, ObjectManager.Me))
                    return;

                Logging.Write("[Relogin] Resuming botbase: {0}", BotManager.Current.Name);
                StartBot();
            }
            catch (Exception ex)
            {
                Logging.Write(Colors.Red, "[Relogin] Resume failed: {0}", ex.Message);
                Logging.WriteException(ex);
            }
        }

        private bool ValidateConfirmedIdentity(ReloginResumeToken token, Styx.WoWInternals.WoWObjects.LocalPlayer? me)
        {
            if (_isClosing || !_resumeBotAfterRelogin || !ReloginManager.IsCurrentResume(token))
            {
                Logging.WriteDebug("[Relogin] Resume cancelled before the bot was started.");
                return false;
            }

            if (!StyxWoW.IsInWorld || me == null || me.BaseAddress == 0U)
            {
                Logging.Write(Colors.Red, "[Relogin] Resume failed: the client is no longer in the world; leaving the bot stopped.");
                return false;
            }

            if (!ReloginManager.TryGetConfirmedIdentity(token, out string expectedCharacter, out string expectedRealm))
            {
                Logging.WriteDebug("[Relogin] Resume cancelled before the bot was started.");
                return false;
            }

            string actualCharacter = me.Name ?? "";
            string actualRealm = string.IsNullOrEmpty(expectedRealm) ? "" : (me.RealmName ?? "");
            if (string.IsNullOrEmpty(actualCharacter)
                || !string.Equals(actualCharacter, expectedCharacter, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(expectedRealm)
                    && (string.IsNullOrEmpty(actualRealm)
                        || !string.Equals(actualRealm, expectedRealm, StringComparison.OrdinalIgnoreCase))))
            {
                Logging.Write(Colors.Red,
                    "[Relogin] Resume failed: character identity mismatch (expected '{0}' on '{1}', found '{2}' on '{3}'); leaving the bot stopped.",
                    expectedCharacter, expectedRealm, actualCharacter, actualRealm);
                return false;
            }

            return true;
        }

        private async Task<bool> TryUpdateAttachedHotkeysAsync(ReloginResumeToken token)
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (_isClosing || !ReloginManager.IsCurrentResume(token))
                    return false;

                if (ReloginManager.UpdateAttachedHotkeys(token, out bool attachmentBusy))
                    return true;

                if (!attachmentBusy)
                    return false;

                await Task.Delay(50);
            }

            return false;
        }

        #endregion

        #region Settings Management (HB 5.4.8 Pattern)

        /// <summary>
        /// Loads all settings after game attachment.
        /// Creates CharacterSettings instance (per-realm/per-character folder).
        /// Pattern from HB 5.4.8.
        /// </summary>
        private static void LoadSettings()
        {
            if (ObjectManager.Wow == null || !StyxWoW.IsInGame || StyxWoW.Me == null)
                return;

            try
            {
                // Create CharacterSettings instance for the current character
                // Pattern from HB 5.4.8 smethod_0() — called after game attachment
                CharacterSettings.Initialize();
                SquadSettings.Initialize();

                // Load other per-character settings
                UISettings.Instance.Load();
                StyxSettings.Instance.Load();
                LevelbotSettings.Instance.Load();
                
                Logging.WriteDebug("[Settings] Loaded settings for character: {0}", StyxWoW.Me?.Name ?? "Unknown");
            }
            catch (Exception ex)
            {
                Logging.WriteException(ex);
            }
        }

        /// <summary>
        /// Saves all settings. Called at app close and before bot start.
        /// Pattern from HB 4.3.4.
        /// </summary>
        private static void SaveSettings()
        {
            try
            {
                if (ObjectManager.Wow == null || !ObjectManager.IsInGame)
                    return;

                UISettings.Instance.Save();
                CharacterSettings.Instance.Save();
                StyxSettings.Instance.Save();
                LevelbotSettings.Instance.Save();
                SquadSettings.Instance?.Save();
                
                Logging.WriteDebug("[Settings] Saved all settings");
            }
            catch (Exception ex)
            {
                Logging.WriteDebug("[Settings] Error saving settings");
                Logging.WriteException(ex);
            }
        }

        #endregion
    }
}
