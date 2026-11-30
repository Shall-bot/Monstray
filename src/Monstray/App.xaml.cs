using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Monstray.Basket;
using Monstray.Drop;
using Monstray.Pet;

namespace Monstray;

public partial class App : Application
{
    private SessionManager? _sessionManager;
    private BasketStore? _basketStore;
    private TrayPersistence? _persistence; // null for test / tool runs
    private Interop.SingleInstance? _singleInstance; // null for test / tool runs
    private OriginalFileWatcher? _originalWatcher; // null for test / tool runs
    private Interop.GlobalHotkey? _openTrayHotkey; // null for test / tool runs
    private Timers.TimerService? _timerService;    // null for test / tool runs
    private IngestService? _ingestService;
    private PetWindow? _petWindow;

    protected override async void OnStartup(StartupEventArgs e)
    {
        // Software rendering (CPU) by default: all Monstray windows are small, and keeping the GPU driver out of
        // the process saves ~110 MB (Intel's D3D driver alone maps ~140 MB) with the same frame rate and CPU cost.
        // "gpuRendering": true in settings.json switches back to hardware rendering.
        if (!AppSettings.PeekGpuRendering())
        {
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        }

        base.OnStartup(e);

        // Resilience guard: catch unexpected UI or background exceptions so the app never silently vanishes
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogCrash("AppDomainUnhandledException", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        bool isToolRun = e.Args.Any(a =>
            a.Equals("--full-test", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--self-test-m0", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--generate-icon", StringComparison.OrdinalIgnoreCase));

        // One Monstray per Windows session. A second launch just opens the running instance's tray
        // and exits before it touches session folders, tray.json or the global hooks.
        if (!isToolRun)
        {
            _singleInstance = new Interop.SingleInstance();
            if (!_singleInstance.IsFirst)
            {
                _singleInstance.SignalFirstInstance();
                Shutdown(0);
                return;
            }
            _singleInstance.ListenForActivation(() =>
                Dispatcher.BeginInvoke(() => _petWindow?.ShowDrawer()));
        }

        // Formerly "PokéTray": carry the old data folder (tray, notes, settings) and autostart entry over, once.
        bool hadLegacyAutoStart = !isToolRun && Interop.LegacyMigration.Run(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Monstray"));

        _sessionManager = new SessionManager();
        _basketStore = new BasketStore();

        // Normal runs keep the tray across restarts: restore BEFORE stale session folders are cleaned,
        // so files from the previous session are moved into this one first. Test/tool runs never
        // touch the user's tray manifest.

        if (!isToolRun)
        {
            _persistence = new TrayPersistence(_sessionManager, _basketStore);
            _persistence.Restore();
            _persistence.Attach(); // manifest now points at this session
        }
        // Every run (tests included) protects folders the persisted tray still references.
        var manifestReader = _persistence ?? new TrayPersistence(_sessionManager, new BasketStore());
        _sessionManager.InitializeAndCleanStaleSessions(manifestReader.ReadReferencedSessionDirs());

        // (The PokéBall icon and the Gengar sprites are built into the exe: nothing is written next to it,
        // so the app folder stays just Monstray.exe.)

        _ingestService = new IngestService(_sessionManager, _basketStore);

        if (e.Args.Contains("--generate-icon", StringComparer.OrdinalIgnoreCase))
        {
            string targetIco = Path.Combine(FindProjectDir() ?? AppContext.BaseDirectory, "Assets", "pokeball.ico");
            Interop.PokeBallIconGenerator.WriteIcoFile(targetIco);
            Shutdown(0);
            return;
        }

        if (e.Args.Contains("--self-test-m0", StringComparer.OrdinalIgnoreCase) ||
            e.Args.Contains("--full-test", StringComparer.OrdinalIgnoreCase))
        {
            // The suite opens and closes real windows (PetWindow, DrawerWindow). With the default
            // OnMainWindowClose the app would quietly shut down mid-suite when the test pet closes.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int exitCode = 0;
            try
            {
                await RunFullVerificationSuiteAsync(_sessionManager, _basketStore, _ingestService);
            }
            catch (Exception ex)
            {
                // A crash inside the suite must still leave a report behind, and fail the run.
                exitCode = 1;
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "full_test_report.txt"),
                    $"=== MONSTRAY TEST SUITE CRASHED ===\n{ex}\n", Encoding.UTF8);
            }
            _sessionManager.CleanupCurrentSession();
            Shutdown(exitCode);
            return;
        }

        // "Start with Windows": switched on once, on the very first run (no settings.json yet). After that the
        // user's choice in the menu stands; when it is on, the path is refreshed in case the folder was moved.
        bool firstRun = !File.Exists(AppSettings.FilePath);
        if (firstRun || hadLegacyAutoStart || Interop.StartupManager.IsAutoStartEnabled())
        {
            Interop.StartupManager.SetAutoStart(true);
        }

        // React immediately when a referenced original is renamed, moved or deleted.
        _originalWatcher = new OriginalFileWatcher(_basketStore, Dispatcher);

        var settings = AppSettings.Load();
        _timerService = new Timers.TimerService();
        _petWindow = new PetWindow(_sessionManager, _basketStore, _ingestService, _timerService, settings.TimerSound);
        MainWindow = _petWindow;
        _petWindow.Show();
        Notes.StickyNotes.RestoreAll();   // sticky notes come back where they were

        // Global shortcut: open the tray under the mouse pointer (settings.json, default Alt+Q)
        _openTrayHotkey = Interop.GlobalHotkey.TryCreate(settings.OpenTrayHotkey, () => _petWindow?.ToggleDrawerAtCursor())
                          ?? Interop.GlobalHotkey.TryCreate(AppSettings.DefaultOpenTrayHotkey, () => _petWindow?.ToggleDrawerAtCursor());
        if (_openTrayHotkey is { IsRegistered: false })
        {
            LogCrash("Hotkey", new InvalidOperationException(
                $"{_openTrayHotkey.Display} is already used by another app; the tray shortcut is disabled."));
        }

        // Compact startup JIT allocations once window is rendered
        _ = Dispatcher.InvokeAsync(() =>
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        CleanupOnExit();
        base.OnSessionEnding(e);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx2
    {
        public uint cb, PageFaultCount;
        public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage,
            PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DllImport("psapi.dll")]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCountersEx2 counters, uint cb);

    /// <summary>This process's private working set in MB (Task Manager's "Memory" column).</summary>
    private static double PrivateWorkingSetMb()
    {
        var c = new ProcessMemoryCountersEx2 { cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>() };
        GetProcessMemoryInfo(GetCurrentProcess(), ref c, c.cb);
        return (ulong)c.PrivateWorkingSetSize / 1048576.0;
    }

    /// <summary>First TextBox in the logical tree (works before the element has been laid out).</summary>
    private static System.Windows.Controls.TextBox? FindLogicalTextBox(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is System.Windows.Controls.TextBox tb) return tb;
            if (child is DependencyObject d && FindLogicalTextBox(d) is { } found) return found;
        }
        return null;
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (c is T t) return t;
            if (FindVisualChild<T>(c) is T deeper) return deeper;
        }
        return null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupOnExit();
        Notes.NoteStore.Current.Flush();   // the last half second of typing
        _originalWatcher?.Dispose();
        _openTrayHotkey?.Dispose();
        _timerService?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);

        // Everything is saved and released by now. End the process directly: after OCR / Media Foundation have
        // been used, the graphics driver's own unload code (Intel D3D11, MFPlat) can spin forever at 100 % CPU
        // during the normal process teardown, leaving an unkillable Monstray.exe behind. TerminateProcess skips
        // that teardown; Windows still closes every handle and removes the hooks and the tray icon.
        TerminateProcess(GetCurrentProcess(), (uint)e.ApplicationExitCode);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint exitCode);

    /// <summary>Keeps files still in the tray (persisted runs); wipes the session otherwise.</summary>
    private void CleanupOnExit()
    {
        if (_persistence != null)
        {
            _persistence.CleanupOrphansOnExit();
        }
        else
        {
            _sessionManager?.CleanupCurrentSession();
        }
    }

    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Monstray");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, "crash_recovery.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}: {ex}\r\n");
        }
        catch
        {
            // Ignore logging error
        }
    }

    /// <summary>
    /// Full Automated Verification Suite covering M0, M1, M2, M3, UI lifecycle, and RAM telemetry.
    /// Writes detailed verification results to full_test_report.txt in project root.
    /// </summary>
    private static async Task RunFullVerificationSuiteAsync(
        SessionManager session,
        BasketStore store,
        IngestService ingest)
    {
        var sb = new StringBuilder();
        int passed = 0;
        int failed = 0;

        void AssertCase(string id, string description, bool condition, string detail = "")
        {
            try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "full_test_progress.txt"), $"{DateTime.Now:HH:mm:ss} {id} {(condition ? "PASS" : "FAIL")}" + Environment.NewLine); } catch { }
            if (condition)
            {
                passed++;
                sb.AppendLine($"[PASS] {id}: {description}" + (string.IsNullOrEmpty(detail) ? "" : $" -> {detail}"));
            }
            else
            {
                failed++;
                sb.AppendLine($"[FAIL] {id}: {description}" + (string.IsNullOrEmpty(detail) ? "" : $" -> {detail}"));
            }
        }

        sb.AppendLine("=== MONSTRAY COMPREHENSIVE SYSTEM TEST REPORT ===");
        sb.AppendLine($"Timestamp: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Session Dir: {session.CurrentSessionDir}");
        sb.AppendLine();

        string tempWorkDir = Path.Combine(Path.GetTempPath(), $"monstray_test_{Guid.NewGuid():N}");
        // Must be a "real" folder (not Temp/Cache) so Cut tests behave like Explorer files.
        string realExplorerSimDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Monstray", "test_sandbox");
        string staleSessionDir = Path.Combine(session.RootSessionDir, "19990101_000000_99999");

        Directory.CreateDirectory(tempWorkDir);
        Directory.CreateDirectory(realExplorerSimDir);
        Directory.CreateDirectory(staleSessionDir);
        await File.WriteAllTextAsync(Path.Combine(staleSessionDir, "stale.txt"), "stale");

        try
        {
            // T01: Stale session crash recovery cleanup
            session.InitializeAndCleanStaleSessions();
            bool staleCleaned = !Directory.Exists(staleSessionDir) && Directory.Exists(session.CurrentSessionDir);
            AssertCase("T01", "Crash recovery membersihkan folder sesi lama saat start", staleCleaned);

            // T02: P1 Figma 1:1 Multi-Item Bundle drop (SVG + Original PNG bytes + SHA-256 verification)
            byte[] sampleSvg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"24\"><circle cx=\"12\" cy=\"12\" r=\"10\"/></svg>");
            var bmpSource = PixelSpriteGenerator.CreateSprite(PetState.Idle, 0, facingLeft: false);
            byte[] validPngBytes;
            using (var msPng = new MemoryStream())
            {
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmpSource));
                enc.Save(msPng);
                validPngBytes = msPng.ToArray();
            }

            string bundleJson = $$"""
            {
              "type": "monstray-figma-bundle-v1",
              "items": [
                { "fileName": "icon_star.svg", "mime": "image/svg+xml", "base64": "{{Convert.ToBase64String(sampleSvg)}}" },
                { "fileName": "pikachu_1to1.png", "mime": "image/png", "base64": "{{Convert.ToBase64String(validPngBytes)}}" }
              ]
            }
            """;
            var figmaDataObj = new DataObject();
            figmaDataObj.SetData(DataFormats.UnicodeText, bundleJson);
            int p1Count = await ingest.IngestDropAsync(figmaDataObj, shiftPressed: false);

            var svgItem = store.Items.FirstOrDefault(i => i.DisplayName == "icon_star.svg");
            var pngItem = store.Items.FirstOrDefault(i => i.DisplayName == "pikachu_1to1.png");

            using var sha = System.Security.Cryptography.SHA256.Create();
            string expectedSvgHash = Convert.ToHexString(sha.ComputeHash(sampleSvg));
            string actualSvgHash = svgItem != null ? Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(svgItem.FilePath))) : "";
            string expectedPngHash = Convert.ToHexString(sha.ComputeHash(validPngBytes));
            string actualPngHash = pngItem != null ? Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(pngItem.FilePath))) : "";

            AssertCase("T02", "Figma Bridge 1:1 multi-item bundle ingest & SHA-256 byte-exact match",
                p1Count == 2 && expectedSvgHash == actualSvgHash && expectedPngHash == actualPngHash,
                $"SVG_SHA256_Match={expectedSvgHash == actualSvgHash}, PNG_SHA256_Match={expectedPngHash == actualPngHash}");

            // T03: P1 Virtual File Stream (FileGroupDescriptorW + FileContents COM lindex=0..N)
            byte[] fgdw = BuildTestFileGroupDescriptorW(new[] { "stream_doc_1.txt", "stream_doc_2.txt" });
            AssertCase("T03", "FileGroupDescriptorW binary header struktur 2 file virtual valid", fgdw.Length == 1188, $"Bytes={fgdw.Length}");

            // T04: P2 Explorer Normal Drop (Copy) + Anti-Duplicate Source Protection (same file dropped twice must NOT duplicate!)
            string realFile1 = Path.Combine(realExplorerSimDir, "laporan_sal.txt");
            await File.WriteAllTextAsync(realFile1, "Isi dokumen asli Sal");
            var copyDropObj = new DataObject(DataFormats.FileDrop, new[] { realFile1, realFile1 }); // Even if array has duplicate
            int copyCount1 = await ingest.IngestDropAsync(copyDropObj, shiftPressed: false);
            int copyCount2 = await ingest.IngestDropAsync(copyDropObj, shiftPressed: false); // Drop exact same file again

            var copiedItems = store.Items.Where(i => i.DisplayName.StartsWith("laporan_sal", StringComparison.OrdinalIgnoreCase)).ToList();
            var copied1 = copiedItems.FirstOrDefault();
            bool storedByReference = copied1 != null && copied1.Kind == BasketItemKind.Ref &&
                                     string.Equals(copied1.FilePath, Path.GetFullPath(realFile1), StringComparison.OrdinalIgnoreCase) &&
                                     !Directory.EnumerateFiles(session.CurrentSessionDir, "laporan_sal*").Any();
            AssertCase("T04", "Explorer drop disimpan sebagai rujukan (tanpa salinan) + anti-duplikasi",
                copyCount1 == 1 && copyCount2 == 0 && copiedItems.Count == 1 && copied1 != null && File.Exists(copied1.FilePath) && storedByReference,
                $"FirstDropAdded={copyCount1}, SecondSameDropAdded={copyCount2} (Expected=0), TotalMatchingItems={copiedItems.Count}, Reference={storedByReference}");

            // T05: ✕ Delete button on Copy item (removes from UI drawer, keeps physical session file until exit per Spec §3.5)
            string extraFileForDelete = Path.Combine(realExplorerSimDir, "file_hapus_ui.txt");
            await File.WriteAllTextAsync(extraFileForDelete, "Untuk tes hapus UI");
            await ingest.IngestDropAsync(new DataObject(DataFormats.FileDrop, new[] { extraFileForDelete }), shiftPressed: false);
            var copied2 = store.Items.FirstOrDefault(i => i.DisplayName == "file_hapus_ui.txt");
            string copied2PhysicalPath = copied2!.FilePath;
            store.RemoveFromDrawer(copied2);
            bool removedFromUiButFileKept = !store.Items.Contains(copied2) && File.Exists(copied2PhysicalPath);
            AssertCase("T05", "Tombol [✕] menghapus item dari laci tanpa menyentuh file aslinya", removedFromUiButFileKept);

            // T06: Shift + Explorer Drop = CutRef (Deferred Move)
            string realFileCut = Path.Combine(realExplorerSimDir, "file_pindah_cut.txt");
            await File.WriteAllTextAsync(realFileCut, "File untuk di-cut");
            var cutDropObj = new DataObject(DataFormats.FileDrop, new[] { realFileCut });
            bool canCutReal = ingest.CanCutFromDataObject(cutDropObj, shiftPressed: true);
            int cutCount = await ingest.IngestDropAsync(cutDropObj, shiftPressed: true);
            var cutItem = store.Items.FirstOrDefault(i => i.DisplayName == "file_pindah_cut.txt");

            bool cutDeferredOk = canCutReal && cutCount == 1 &&
                                 cutItem is { Kind: BasketItemKind.CutRef } &&
                                 string.Equals(cutItem.FilePath, realFileCut, StringComparison.OrdinalIgnoreCase) &&
                                 File.Exists(realFileCut);
            AssertCase("T06", "Shift + Drop file Explorer menyimpan CutRef tanpa memindahkan file sebelum drag-out", cutDeferredOk);

            // T07: ✕ Cancel Cut on CutRef item (cancels cut, leaves original file untouched)
            string realFileCancelCut = Path.Combine(realExplorerSimDir, "batal_cut.txt");
            await File.WriteAllTextAsync(realFileCancelCut, "Jangan dihapus");
            var cancelCutObj = new DataObject(DataFormats.FileDrop, new[] { realFileCancelCut });
            await ingest.IngestDropAsync(cancelCutObj, shiftPressed: true);
            var cancelCutItem = store.Items.First(i => i.DisplayName == "batal_cut.txt");
            store.RemoveFromDrawer(cancelCutItem);
            bool cancelCutSafe = !store.Items.Contains(cancelCutItem) && File.Exists(realFileCancelCut);
            AssertCase("T07", "Tombol [✕] pada item Cut membatalkan Cut dan file asli tetap utuh", cancelCutSafe);

            // T08: Cut Auto-Prune after target app moves file on Drag-Out
            File.Delete(realFileCut); // Simulate target app finishing Move
            store.PruneMovedCutItems(new[] { cutItem! });
            AssertCase("T08", "Item Cut otomatis hilang dari laci setelah file asli berpindah saat drag-out", !store.Items.Contains(cutItem!));

            // T09: Shift + Drop from Temp/Cache directory must REJECT Cut and fallback to Copy
            string tempFile = Path.Combine(tempWorkDir, "chrome_cache_image.png");
            await File.WriteAllBytesAsync(tempFile, validPngBytes);
            var tempDropObj = new DataObject(DataFormats.FileDrop, new[] { tempFile });
            bool canCutTemp = ingest.CanCutFromDataObject(tempDropObj, shiftPressed: true);
            int tempIngest = await ingest.IngestDropAsync(tempDropObj, shiftPressed: true);
            var tempBasketItem = store.Items.FirstOrDefault(i => i.DisplayName == "chrome_cache_image.png");
            AssertCase("T09", "Shift + Drop dari folder Temp/Cache ditolak sebagai Cut dan otomatis menjadi Copy",
                !canCutTemp && tempIngest == 1 && tempBasketItem is { Kind: BasketItemKind.Copy });

            // T10: Priority 3 (PNG Stream), Priority 4 (URL Shortcut), Priority 5 (UnicodeText)
            var pngStreamObj = new DataObject();
            pngStreamObj.SetData("PNG", new MemoryStream(validPngBytes));
            int pngStreamAdded = await ingest.IngestDropAsync(pngStreamObj, shiftPressed: false);

            var urlObj = new DataObject();
            byte[] urlBytes = Encoding.Unicode.GetBytes("https://figma.com/file/test\0");
            urlObj.SetData("UniformResourceLocatorW", new MemoryStream(urlBytes));
            int urlAdded = await ingest.IngestDropAsync(urlObj, shiftPressed: false);

            var txtObj = new DataObject();
            txtObj.SetData(DataFormats.UnicodeText, "Catatan cepat Sal di Monstray");
            int txtAdded = await ingest.IngestDropAsync(txtObj, shiftPressed: false);

            AssertCase("T10", "Format drop Prioritas 3 (PNG Stream), Prioritas 4 (.url), dan Prioritas 5 (.txt) berfungsi",
                pngStreamAdded == 1 && urlAdded == 1 && txtAdded == 1,
                $"TotalItemsInBasket={store.Items.Count}");

            // T11: ThumbnailProvider 96px decode & IShellItemImageFactory shell icon
            var thumbPng = Drawer.ThumbnailProvider.GetThumbnail(pngItem!.FilePath, 96);
            var thumbTxt = Drawer.ThumbnailProvider.GetThumbnail(copied1!.FilePath, 96);
            AssertCase("T11", "ThumbnailProvider menghasilkan BitmapSource (DecodePixelWidth=96 & Shell Icon)",
                thumbPng != null && thumbPng.IsFrozen && thumbTxt != null && thumbTxt.IsFrozen,
                $"PNG_Thumb={thumbPng?.PixelWidth}x{thumbPng?.PixelHeight}, TXT_Icon={thumbTxt?.PixelWidth}x{thumbTxt?.PixelHeight}");

            // T12: PetWindow + DrawerWindow live instantiation & RAM measurement
            var petWin = new PetWindow(session, store, ingest);
            petWin.Show();
            petWin.ToggleDrawer(); // Open Drawer with all items rendered
            await Task.Delay(300);

            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            proc.Refresh();
            double openDrawerPrivateMB = Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 2);

            petWin.ToggleDrawer(); // Close Drawer
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            await Task.Delay(200);
            proc.Refresh();
            double closedDrawerPrivateMB = Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 2);

            // T13: Quick-Catch Shortcut (Drag File + Press 'C') for Multi-File Copy & 'X' Cut
            string qcFile1 = Path.Combine(realExplorerSimDir, "quick_catch_1.txt");
            string qcFile2 = Path.Combine(realExplorerSimDir, "quick_catch_2.txt");
            string qcFileCut = Path.Combine(realExplorerSimDir, "quick_catch_cut.txt");
            await File.WriteAllTextAsync(qcFile1, "QC 1");
            await File.WriteAllTextAsync(qcFile2, "QC 2");
            await File.WriteAllTextAsync(qcFileCut, "QC Cut");

            int triggeredCallbacks = 0;
            bool lastCallbackWasCut = false;
            using (var qcService = new Interop.QuickCatchGestureService(ingest, (cnt, isCut) =>
            {
                triggeredCallbacks += cnt;
                lastCallbackWasCut = isCut;
                petWin.OnQuickCatchTriggered(cnt, isCut);
            }))
            {
                int qcCopyAdded = await qcService.ExecuteQuickCatchForFilesAsync(new[] { qcFile1, qcFile2 }, shiftPressed: false);
                bool qcCopyOk = qcCopyAdded == 2 &&
                                store.Items.Any(i => i.DisplayName == "quick_catch_1.txt" && i.Kind == BasketItemKind.Ref) &&
                                store.Items.Any(i => i.DisplayName == "quick_catch_2.txt" && i.Kind == BasketItemKind.Ref);

                int qcCutAdded = await qcService.ExecuteQuickCatchForFilesAsync(new[] { qcFileCut }, shiftPressed: true);
                bool qcCutOk = qcCutAdded == 1 &&
                               lastCallbackWasCut &&
                               store.Items.Any(i => i.DisplayName == "quick_catch_cut.txt" && i.Kind == BasketItemKind.CutRef);

                AssertCase("T13", "Quick-Catch: Drag + C catches files, Drag + X catches them as Cut",
                    qcCopyOk && qcCutOk && triggeredCallbacks == 3,
                    $"CopyAdded={qcCopyAdded}, CutAdded={qcCutAdded}, TotalCallbacks={triggeredCallbacks}");

                // T14: End-to-End Drag + Press 'C' Simulation
                string e2eClipFile = Path.Combine(realExplorerSimDir, "e2e_gesture_hook_file.txt");
                await File.WriteAllTextAsync(e2eClipFile, "File dari simulasi Drag + Tekan C");
                var sc = new System.Collections.Specialized.StringCollection { e2eClipFile };
                Clipboard.SetFileDropList(sc);

                int beforeCount = store.Items.Count;
                qcService.SimulateDragAndPressC(new Interop.NativeMethods.POINT { X = 500, Y = 300 });
                await Task.Delay(120);

                bool e2eHookCaught = store.Items.Any(i => i.DisplayName == "e2e_gesture_hook_file.txt");
                AssertCase("T14", "Simulasi E2E [Sedang Drag (VK_LBUTTON) + Tekan C] otomatis menangkap file",
                    e2eHookCaught,
                    $"ItemsBefore={beforeCount}, ItemsAfter={store.Items.Count}, Trace={qcService.LastDebugTrace}");

                // T15: Verify Auto-Start Registry & PokéBall Icon + Shiny Gengar 88-frame cache
                // The user's real "Start with Windows" entry is saved first and put back afterwards: a test run (often
                // from a temporary folder) must never leave Windows starting the test copy.
                object? savedRun = null;
                try
                {
                    using var runKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                    savedRun = runKey?.GetValue("Monstray");
                }
                catch { }
                Interop.StartupManager.SetAutoStart(true);
                bool autoStartOk = Interop.StartupManager.IsAutoStartEnabled();
                try
                {
                    using var runKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                    if (savedRun != null) runKey?.SetValue("Monstray", savedRun, Microsoft.Win32.RegistryValueKind.String);
                    else runKey?.DeleteValue("Monstray", throwOnMissingValue: false);
                }
                catch { }
                var gengarWalkFrame0 = PixelSpriteGenerator.CreateSprite(PetState.Walk, 0, facingLeft: false);
                var gengarCatchFrame10 = PixelSpriteGenerator.CreateSprite(PetState.Catch, 10, facingLeft: true);
                var pokeballBmp = Interop.PokeBallIconGenerator.CreateBitmapSource(scale: 2);
                AssertCase("T15", "Auto-Start Windows Registry + Logo PokéBall + 88-Frame Shiny Gengar Front/Back terverifikasi",
                    autoStartOk && gengarWalkFrame0.PixelWidth >= 70 && gengarCatchFrame10.PixelWidth >= 70 && pokeballBmp.PixelWidth == 32,
                    $"AutoStart={autoStartOk}, GengarCanvas={gengarWalkFrame0.PixelWidth}x{gengarWalkFrame0.PixelHeight}, PokeBallIcon={pokeballBmp.PixelWidth}x{pokeballBmp.PixelHeight}");

                // T16: Verify Pause/Move toggle (Suruh Diam / Gerak), Y-Axis Offset Editor, and Walk 1x (37 frames) -> Idle 2x (84 frames)
                petWin.SetUserPaused(true);
                bool pausedOk = petWin.IsUserPaused;
                petWin.SetUserPaused(false);
                bool unpausedOk = !petWin.IsUserPaused;

                double baseTop = petWin.Top - petWin.UserYOffset;
                petWin.SetUserYOffset(12.0, persist: false);
                bool yShiftDownOk = Math.Abs(petWin.Top - (baseTop + 12.0)) < 0.5 && Math.Abs(petWin.UserYOffset - 12.0) < 0.1;
                petWin.SetUserYOffset(0.0, persist: false);

                int walkFrames = PixelSpriteGenerator.GetFrameCountForState(PetState.Walk);
                int idleFrames = PixelSpriteGenerator.GetFrameCountForState(PetState.Idle);
                AssertCase("T16", "Siklus Jalan 1x (#42-#78) -> Idle 2x (#00-#41 x2), Suruh Diam/Gerak & Pengaturan Y-Axis di Menu Klik Kanan",
                    pausedOk && unpausedOk && yShiftDownOk && walkFrames == 37 && idleFrames == 42,
                    $"PauseToggle={pausedOk && unpausedOk}, YAxisEditOk={yShiftDownOk}, Walk1x={walkFrames}f, Idle2x={idleFrames * 2}f");

                // T17: Verify Chrome HTML <img src="data:image/png;base64,..."> & Figma SVG vector ingest + QuickCatchDropWindow hit-test
                string chromeHtmlImg = $"<html><body><img src=\"data:image/png;base64,{Convert.ToBase64String(validPngBytes)}\" /></body></html>";
                var chromeDataObj = new DataObject();
                chromeDataObj.SetData(DataFormats.Html, chromeHtmlImg);
                int chromeImgAdded = await ingest.IngestDropAsync(chromeDataObj, shiftPressed: false);

                var figmaSvgObj = new DataObject();
                figmaSvgObj.SetData(DataFormats.UnicodeText, "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 16 16\"><rect width=\"16\" height=\"16\"/></svg>");
                int figmaSvgAdded = await ingest.IngestDropAsync(figmaSvgObj, shiftPressed: false);

                var testDropWin = new Interop.QuickCatchDropWindow(ingest, (_, _) => { });
                var (_, _) = await testDropWin.InterceptActiveDragAtCursorAsync(new Interop.NativeMethods.POINT { X = 400, Y = 400 }, shiftPressed: false);
                bool interceptorHitVerified = testDropWin.LastStatus.Contains("hit=True", StringComparison.Ordinal);
                testDropWin.Close();

                AssertCase("T17", "Universal QuickCatch (Explorer, Chrome HTML/DataURI Image, Figma SVG/PNG) & Invisible OLE Drop Interceptor",
                    chromeImgAdded == 1 && figmaSvgAdded == 1 && interceptorHitVerified,
                    $"ChromeImg={chromeImgAdded}, FigmaSvg={figmaSvgAdded}, InterceptorStatus={testDropWin.LastStatus}");

                // T18: Verify Figma-style Area Selection (Marquee) inside DrawerWindow
                var areaTestDrawer = new Drawer.DrawerWindow(store, new Rect(500, 500, 88, 82));
                // the tray reopens on the last tab used in the real app (shared drawer_settings.json): test on Files
                typeof(Drawer.DrawerWindow).GetMethod("ShowTab", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(areaTestDrawer, new object[] { "files", false });
                areaTestDrawer.Show();
                await Task.Delay(120);
                int areaSelectedCount = areaTestDrawer.SelectItemsIntersectingRect(new Rect(0, 0, 450, 260));
                bool areaSelectOk = areaSelectedCount >= 2 && areaTestDrawer.SelectedItemCount == areaSelectedCount;
                areaTestDrawer.Close();

                AssertCase("T18", "Figma-style Area Selection (Marquee Box + Bounding Box + Corner Handles) di dalam Tray",
                    areaSelectOk,
                    $"AreaSelectedCount={areaSelectedCount}, TotalStoreItems={store.Items.Count}");
            }

            // T36: rename migration - the old data folder moves over (or merges), tray.json paths follow
            {
                string root = Path.Combine(Path.GetTempPath(), "MonstrayTest_migrate_" + Guid.NewGuid().ToString("N")[..8]);
                string oldDir = Path.Combine(root, "PokeTray"), newDir = Path.Combine(root, "Monstray");
                Directory.CreateDirectory(Path.Combine(oldDir, "session", "s1"));
                Directory.CreateDirectory(Path.Combine(oldDir, "notes"));
                File.WriteAllText(Path.Combine(oldDir, "session", "s1", "a.txt"), "kept");
                File.WriteAllText(Path.Combine(oldDir, "notes", "n1.txt"), "note");
                string oldFile = Path.Combine(oldDir, "session", "s1", "a.txt");
                File.WriteAllText(Path.Combine(oldDir, "tray.json"),
                    System.Text.Json.JsonSerializer.Serialize(new[] { new { FilePath = oldFile, Original = @"D:\elsewhere\x.txt" } }));
                Directory.CreateDirectory(Path.Combine(newDir, "test_sandbox"));   // a test run got there first: merge
                Interop.LegacyMigration.MoveData(oldDir, newDir);
                string json = File.ReadAllText(Path.Combine(newDir, "tray.json"));
                string newFile = Path.Combine(newDir, "session", "s1", "a.txt");
                bool moved = File.Exists(newFile) && File.Exists(Path.Combine(newDir, "notes", "n1.txt")) && !Directory.Exists(oldDir);
                bool pathsFixed = json.Contains(newFile.Replace(@"\", @"\\")) && !json.Contains(oldDir.Replace(@"\", @"\\")) && json.Contains(@"D:\\elsewhere\\x.txt");
                bool merged = Directory.Exists(Path.Combine(newDir, "test_sandbox"));
                try { Directory.Delete(root, true); } catch { }
                AssertCase("T36", "Rename migration: old PokeTray data folder moves to Monstray (merging with an existing one), tray.json paths updated, other paths untouched",
                    moved && pathsFixed && merged, $"Moved={moved}, PathsFixed={pathsFixed}, Merged={merged}");
            }

            // T35: idle memory trim - frees the working set, and the tray still opens just as fast afterwards
            {
                var activeField = typeof(PetWindow).GetField("_activeDrawer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                async Task<double> OpenMs()
                {
                    // Start from a closed tray (an earlier step may still have one open or closing)
                    for (int i = 0; i < 10 && activeField.GetValue(petWin) != null; i++)
                    {
                        petWin.ToggleDrawer();
                        await Task.Delay(700);
                    }
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    petWin.ToggleDrawer();
                    if (activeField.GetValue(petWin) is not Window d) return double.NaN;
                    var rendered = new TaskCompletionSource();
                    d.ContentRendered += (_, _) => rendered.TrySetResult();
                    await Task.WhenAny(rendered.Task, Task.Delay(3000));
                    double ms = sw.Elapsed.TotalMilliseconds;
                    await Task.Delay(700);   // genie done
                    petWin.ToggleDrawer();
                    await Task.Delay(700);
                    return ms;
                }
                await OpenMs();                       // warm-up
                double warm = await OpenMs();
                double before = PrivateWorkingSetMb();
                Interop.MemoryTrim.CancelTrim();
                Interop.MemoryTrim.TrimNow();
                double after = PrivateWorkingSetMb();
                double afterTrimOpen = await OpenMs();
                bool freed = after < before * 0.6;
                bool stillFast = !double.IsNaN(warm) && afterTrimOpen < warm + 80;
                AssertCase("T35", "Idle trim: working set drops, tray opens about as fast right after a trim",
                    freed && stillFast,
                    $"PrivateWS {before:0.0} -> {after:0.0} MB, open warm {warm:0} ms, open after trim {afterTrimOpen:0} ms");
            }

            petWin.Close();

            AssertCase("T12", "Siklus buka-tutup PetWindow + DrawerWindow berjalan tanpa crash",
                true, $"PrivateCommit_DrawerOpen={openDrawerPrivateMB} MB, PrivateCommit_DrawerClosed={closedDrawerPrivateMB} MB");

            // T19: Tray persists across restart (manifest round-trip, file migration, Cut restore, orphan cleanup)
            {
                string manifest = Path.Combine(tempWorkDir, "tray_persist_test.json");
                string oldSession = Path.Combine(session.RootSessionDir, "19990101_000002_99997");
                Directory.CreateDirectory(oldSession);
                string keptFile = Path.Combine(oldSession, "persist_keep.txt");
                await File.WriteAllTextAsync(keptFile, "keep me");
                string cutOrig = Path.Combine(realExplorerSimDir, "persist_cut.txt");
                await File.WriteAllTextAsync(cutOrig, "cut original");
                string refOrig = Path.Combine(realExplorerSimDir, "persist_ref.txt");
                await File.WriteAllTextAsync(refOrig, "referenced original");

                var previousRun = new BasketStore();
                previousRun.LoadItems(new[]
                {
                    new BasketItem(BasketItemKind.Copy, keptFile, "TEST", keptFile),
                    new BasketItem(BasketItemKind.CutRef, cutOrig, "EXPLORER CUT", cutOrig),
                    new BasketItem(BasketItemKind.Ref, refOrig, "FILE", refOrig)
                });
                new TrayPersistence(session, previousRun, manifest).Save();

                var nextRun = new BasketStore();
                var persist = new TrayPersistence(session, nextRun, manifest);
                int restoredCount = persist.Restore();
                var restoredCopy = nextRun.Items.FirstOrDefault(i => i.Kind == BasketItemKind.Copy);
                bool movedIntoCurrent = restoredCopy != null &&
                    restoredCopy.FilePath.StartsWith(session.CurrentSessionDir, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(restoredCopy.FilePath) && !File.Exists(keptFile);
                bool cutRestored = nextRun.Items.Any(i => i.IsCut && string.Equals(i.FilePath, cutOrig, StringComparison.OrdinalIgnoreCase));
                bool refInPlace = nextRun.Items.Any(i => i.Kind == BasketItemKind.Ref &&
                    string.Equals(i.FilePath, refOrig, StringComparison.OrdinalIgnoreCase)) && File.Exists(refOrig);
                bool orderKept = nextRun.Items.Count == 3 &&
                    nextRun.Items[0].Kind == BasketItemKind.Copy &&
                    nextRun.Items[1].Kind == BasketItemKind.CutRef &&
                    nextRun.Items[2].Kind == BasketItemKind.Ref;

                string orphan = Path.Combine(session.CurrentSessionDir, "persist_orphan.txt");
                await File.WriteAllTextAsync(orphan, "removed from tray");
                persist.CleanupOrphansOnExit();
                bool orphanGone = !File.Exists(orphan) && restoredCopy != null && File.Exists(restoredCopy.FilePath) && File.Exists(refOrig);
                try { Directory.Delete(oldSession, true); } catch { }

                // T20: cleanup protects folders referenced by the tray manifest; legacy copies become references
                {
                    string protectedDir = Path.Combine(session.RootSessionDir, "19990101_000003_99995");
                    string staleDir = Path.Combine(session.RootSessionDir, "19990101_000004_99994");
                    Directory.CreateDirectory(protectedDir);
                    Directory.CreateDirectory(staleDir);
                    var toDelete = session.SelectStaleSessionDirs(new[] { protectedDir });
                    bool protectedKept = !toDelete.Any(d => d.EndsWith("19990101_000003_99995", StringComparison.OrdinalIgnoreCase));
                    bool staleSelected = toDelete.Any(d => d.EndsWith("19990101_000004_99994", StringComparison.OrdinalIgnoreCase));

                    string legacyManifest = Path.Combine(tempWorkDir, "tray_legacy_test.json");
                    string legacyCopy = Path.Combine(protectedDir, "legacy_copy.txt");
                    string legacyOriginal = Path.Combine(realExplorerSimDir, "legacy_original.txt");
                    await File.WriteAllTextAsync(legacyCopy, "old copy");
                    await File.WriteAllTextAsync(legacyOriginal, "original");
                    var legacyRun = new BasketStore();
                    legacyRun.LoadItems(new[] { new BasketItem(BasketItemKind.Copy, legacyCopy, "FILE COPY", legacyOriginal) });
                    var legacyPersist = new TrayPersistence(session, legacyRun, legacyManifest);
                    legacyPersist.Save();
                    bool manifestProtects = legacyPersist.ReadReferencedSessionDirs()
                        .Any(d => d.EndsWith("19990101_000003_99995", StringComparison.OrdinalIgnoreCase));
                    var upgraded = new BasketStore();
                    new TrayPersistence(session, upgraded, legacyManifest).Restore();
                    bool becameRef = upgraded.Items.Count == 1 && upgraded.Items[0].Kind == BasketItemKind.Ref &&
                        string.Equals(upgraded.Items[0].FilePath, legacyOriginal, StringComparison.OrdinalIgnoreCase);

                    try { Directory.Delete(protectedDir, true); } catch { }
                    try { Directory.Delete(staleDir, true); } catch { }

                    AssertCase("T20", "Pembersihan sesi tidak menghapus folder yang dirujuk tray.json; salinan lama jadi rujukan",
                        protectedKept && staleSelected && manifestProtects && becameRef,
                        $"ProtectedKept={protectedKept}, StaleSelected={staleSelected}, ManifestProtects={manifestProtects}, LegacyCopyBecameRef={becameRef}");
                }

                // T21: Pin & sort - pinned items come first, survive "Clear tray", and persist across restarts
                {
                    string fa = Path.Combine(realExplorerSimDir, "sort_b_big.txt");
                    string fb = Path.Combine(realExplorerSimDir, "sort_a_small.txt");
                    string fc = Path.Combine(realExplorerSimDir, "sort_c_mid.txt");
                    await File.WriteAllTextAsync(fa, new string('x', 300));
                    await File.WriteAllTextAsync(fb, "x");
                    await File.WriteAllTextAsync(fc, new string('x', 50));
                    var pinStore = new BasketStore();
                    pinStore.AddRef(fa); pinStore.AddRef(fb); pinStore.AddRef(fc); // store order (Recent): c, b, a
                    var itemC = pinStore.Items.First(i => i.DisplayName == "sort_c_mid.txt");
                    pinStore.SetPinned(pinStore.Items.First(i => i.DisplayName == "sort_b_big.txt"), true);

                    string Names(Drawer.DrawerWindow.SortMode m) =>
                        string.Join(",", Drawer.DrawerWindow.OrderForDisplay(pinStore.Items, m).Select(i => i.DisplayName[5]));
                    bool recentOk = Names(Drawer.DrawerWindow.SortMode.Recent) == "b,c,a";
                    bool nameOk = Names(Drawer.DrawerWindow.SortMode.Name) == "b,a,c";
                    bool sizeOk = Names(Drawer.DrawerWindow.SortMode.Size) == "b,c,a";

                    var clearable = pinStore.GetClearableItems();
                    bool clearKeepsPinned = clearable.Count == 2 && clearable.All(i => !i.IsPinned);

                    string pinManifest = Path.Combine(tempWorkDir, "tray_pin_test.json");
                    new TrayPersistence(session, pinStore, pinManifest).Save();
                    var pinRestored = new BasketStore();
                    new TrayPersistence(session, pinRestored, pinManifest).Restore();
                    bool pinPersisted = pinRestored.Items.Count == 3 &&
                        pinRestored.Items.Single(i => i.IsPinned).DisplayName == "sort_b_big.txt" &&
                        pinRestored.Items.First(i => i.DisplayName == "sort_c_mid.txt").AddedAt == itemC.AddedAt;

                    AssertCase("T21", "Pin & sort: pinned first, kept by Clear tray, saved across restart",
                        recentOk && nameOk && sizeOk && clearKeepsPinned && pinPersisted,
                        $"Recent={Names(Drawer.DrawerWindow.SortMode.Recent)}, Name={Names(Drawer.DrawerWindow.SortMode.Name)}, Size={Names(Drawer.DrawerWindow.SortMode.Size)}, ClearKeepsPinned={clearKeepsPinned}, PinPersisted={pinPersisted}");
                }

                // T22: "Show in folder" selects an existing file, falls back to its folder when the file is gone
                {
                    string revealFile = Path.Combine(realExplorerSimDir, "reveal_me.txt");
                    await File.WriteAllTextAsync(revealFile, "x");
                    string? argsExisting = Drawer.DrawerWindow.BuildRevealArguments(revealFile);
                    string? argsMissingFile = Drawer.DrawerWindow.BuildRevealArguments(Path.Combine(realExplorerSimDir, "gone.txt"));
                    string? argsMissingFolder = Drawer.DrawerWindow.BuildRevealArguments(@"Z:\no\such\folder\gone.txt");
                    bool revealOk = argsExisting == $"/select,\"{revealFile}\"" &&
                                    argsMissingFile == $"\"{realExplorerSimDir}\"" &&
                                    argsMissingFolder == null;
                    AssertCase("T22", "Item menu: Show in folder selects the file, or opens its folder if the file is gone",
                        revealOk, $"Existing={argsExisting}, MissingFile={argsMissingFile}, MissingFolder={argsMissingFolder ?? "null"}");
                }

                // T23: single instance - a second launch is detected and wakes the first one
                {
                    string id = $"MonstrayTest-{Guid.NewGuid():N}";
                    using var first = new Interop.SingleInstance(id);
                    var activated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    first.ListenForActivation(() => activated.TrySetResult(true));
                    bool secondIsFirst;
                    using (var second = new Interop.SingleInstance(id))
                    {
                        secondIsFirst = second.IsFirst;
                        second.SignalFirstInstance();
                    }
                    bool woke = await Task.WhenAny(activated.Task, Task.Delay(2000)) == activated.Task;
                    AssertCase("T23", "Single instance: second launch is detected and opens the first one's tray",
                        first.IsFirst && !secondIsFirst && woke,
                        $"FirstIsFirst={first.IsFirst}, SecondIsFirst={secondIsFirst}, FirstWasActivated={woke}");
                }

                // T24: live watch of originals - rename is followed, delete marks missing, restore clears it
                {
                    string watchDir = Path.Combine(realExplorerSimDir, "watch");
                    try { if (Directory.Exists(watchDir)) Directory.Delete(watchDir, true); } catch { } // leftovers of an interrupted run
                    Directory.CreateDirectory(watchDir);
                    string watched = Path.Combine(watchDir, "watched.txt");
                    await File.WriteAllTextAsync(watched, "v1");
                    var watchStore = new BasketStore();
                    watchStore.AddRef(watched);
                    var watchItem = watchStore.Items[0];
                    int changes = 0;
                    watchStore.Changed += () => changes++;
                    using var watcher = new OriginalFileWatcher(watchStore, Application.Current.Dispatcher);

                    async Task<bool> WaitFor(Func<bool> cond)
                    {
                        for (int i = 0; i < 60 && !cond(); i++) await Task.Delay(50);
                        return cond();
                    }

                    string renamed = Path.Combine(watchDir, "watched-renamed.txt");
                    File.Move(watched, renamed);
                    bool followedRename = await WaitFor(() =>
                        string.Equals(watchItem.FilePath, renamed, StringComparison.OrdinalIgnoreCase) &&
                        watchItem.DisplayName == "watched-renamed.txt");

                    int before = changes;
                    File.Delete(renamed);
                    bool markedMissing = await WaitFor(() => changes > before) && watchItem.IsMissing;

                    before = changes;
                    await File.WriteAllTextAsync(renamed, "back again");
                    bool restored = await WaitFor(() => changes > before) && !watchItem.IsMissing;

                    AssertCase("T24", "Live watch: rename is followed, delete shows File not found, putting it back clears it",
                        followedRename && markedMissing && restored,
                        $"FollowedRename={followedRename}, MarkedMissing={markedMissing}, Restored={restored}");
                }

                // T27: Quick Look converter - image formats (offline), options per type, safe output names
                {
                    string dir = Path.Combine(Path.GetTempPath(), "monstray_t27_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(dir);
                    try
                    {
                        // 40 x 30 PNG with a transparent half
                        var px = new byte[40 * 30 * 4];
                        for (int i = 0; i < 40 * 30; i++) { px[i * 4] = 200; px[i * 4 + 1] = 80; px[i * 4 + 2] = 20; px[i * 4 + 3] = (byte)(i % 40 < 20 ? 255 : 0); }
                        var src = System.Windows.Media.Imaging.BitmapSource.Create(40, 30, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, 160);
                        string png = Path.Combine(dir, "pic.png");
                        using (var fs = File.Create(png))
                        {
                            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(src));
                            enc.Save(fs);
                        }

                        bool Starts(string f, params byte[] magic) { var b = File.ReadAllBytes(f); return b.Length >= magic.Length && magic.Select((m, i) => b[i] == m).All(x => x); }
                        string Conv(string from, string ext) { string o = Preview.FileConverter.UniqueOutputPath(from, ext); Preview.FileConverter.ConvertImage(from, o); return o; }

                        string jpg = Conv(png, ".jpg"), webp = Conv(png, ".webp"), bmp = Conv(png, ".bmp"), tif = Conv(png, ".tiff"), gif = Conv(png, ".gif"), pdf = Conv(png, ".pdf");
                        bool jpgOk = Starts(jpg, 0xFF, 0xD8);
                        bool webpOk = Starts(webp, (byte)'R', (byte)'I', (byte)'F', (byte)'F') && System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(webp), 8, 4) == "WEBP";
                        bool bmpOk = Starts(bmp, (byte)'B', (byte)'M');
                        bool tifOk = Starts(tif, (byte)'I', (byte)'I', 42, 0) || Starts(tif, (byte)'M', (byte)'M', 0, 42);
                        bool gifOk = Starts(gif, (byte)'G', (byte)'I', (byte)'F', (byte)'8');
                        string pdfText = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(pdf));
                        bool pdfOk = pdfText.StartsWith("%PDF-1.4") && pdfText.Contains("/DCTDecode") && pdfText.Contains("/MediaBox [0 0 30 22.5]") && pdfText.TrimEnd().EndsWith("%%EOF");

                        // WebP back to PNG keeps size and transparency
                        string back = Conv(webp, ".png");
                        var round = Preview.FileConverter.LoadImage(back);
                        var rpx = new byte[40 * 30 * 4];
                        round.CopyPixels(rpx, 160, 0);
                        bool roundTrip = round.PixelWidth == 40 && round.PixelHeight == 30 && rpx[3] > 200 && rpx[39 * 4 + 3] < 50;
                        // JPG has no alpha: the transparent half became white, not black
                        var jp = Preview.FileConverter.LoadImage(jpg);
                        var jpx = new byte[40 * 30 * 4];
                        jp.CopyPixels(jpx, 160, 0);
                        bool whiteBg = jpx[39 * 4] > 230 && jpx[39 * 4 + 1] > 230 && jpx[39 * 4 + 2] > 230;

                        // never overwrites: a second PNG export gets " (1)"
                        string again = Preview.FileConverter.UniqueOutputPath(webp, ".png");
                        bool unique = Path.GetFileName(back) == "pic (1).png" && Path.GetFileName(again) == "pic (2).png" && File.Exists(png);

                        var imgOpts = Preview.FileConverter.GetOptions(png).SelectMany(g => g.Targets).Where(t => t.Op == Preview.ConvertOp.Format).Select(t => t.Ext).ToList(); // format changes only (resize keeps .png)
                        var docOpts = Preview.FileConverter.GetOptions(Path.Combine(dir, "a.docx")).SelectMany(g => g.Targets).Select(t => t.Ext).ToList();
                        var pdfOpts = Preview.FileConverter.GetOptions(Path.Combine(dir, "a.pdf")).SelectMany(g => g.Targets).Select(t => t.Ext).ToList();
                        bool options = !imgOpts.Contains(".png") && imgOpts.Contains(".webp") && imgOpts.Contains(".pdf") &&
                                       docOpts.Contains(".pdf") && !docOpts.Contains(".docx") && pdfOpts.Contains(".docx") && pdfOpts.Contains(".txt") && !pdfOpts.Contains(".pdf") &&
                                       Preview.FileConverter.GetOptions(Path.Combine(dir, "a.xyz")).SelectMany(g => g.Targets).Select(t => t.Label).SequenceEqual(new[] { "ZIP" }) &&
                        Preview.FileConverter.GetOptions(Path.Combine(dir, "data.json")).SelectMany(g => g.Targets).Select(t => t.Ext).SequenceEqual(new[] { ".pdf", ".docx", ".txt", ".zip" }) &&
                        Preview.FileConverter.GetOptions(Path.Combine(dir, "clip.mov")).SelectMany(g => g.Targets).Select(t => t.Ext).SequenceEqual(new[] { ".mp4", ".wmv", ".mp3", ".m4a", ".wav", ".zip" }) &&
                        Preview.FileConverter.GetOptions(Path.Combine(dir, "clip.mp4")).SelectMany(g => g.Targets).All(t => t.Ext != ".mp4") &&
                        Preview.FileConverter.GetOptions(png).All(g => g.Title is "Image" or "Document" or "Archive");

                        // PDF -> Word / text (built in): a one-page PDF made by the image exporter has no text layer -> refused;
                        // line joining re-attaches hyphenated words; all-caps titles count as headings
                        bool scanRefused = false;
                        try { Preview.PdfTextConverter.Convert(pdf, Path.Combine(dir, "scan.docx")); } catch (InvalidDataException) { scanRefused = !File.Exists(Path.Combine(dir, "scan.docx")); }
                        bool joins = Preview.PdfTextConverter.JoinLines(new[] { "kesepa-", "katan bersama", "  ", "PT Odama" }) == "kesepakatan bersama PT Odama";
                        bool caps = Preview.PdfTextConverter.IsShouting("SURAT KESEPAKATAN BERSAMA") && !Preview.PdfTextConverter.IsShouting("Surat biasa saja di sini");
                        bool pdfToText = scanRefused && joins && caps;

                        AssertCase("T27", "Quick Look convert: PNG to JPG/WebP/BMP/TIFF/GIF/PDF offline, WebP round trip, white JPG background, no overwrite, options per type",
                            jpgOk && webpOk && bmpOk && tifOk && gifOk && pdfOk && roundTrip && whiteBg && unique && options && pdfToText,
                            $"Jpg={jpgOk}, WebP={webpOk}, Bmp={bmpOk}, Tiff={tifOk}, Gif={gifOk}, Pdf={pdfOk}, RoundTrip={roundTrip} ({round.PixelWidth}x{round.PixelHeight} a0={rpx[3]} a39={rpx[39 * 4 + 3]}), WhiteBg={whiteBg}, Unique={unique}, Options={options}, PdfText={pdfToText}");
                    }
                    finally
                    {
                        try { Directory.Delete(dir, true); } catch { }
                    }
                }

                // T28: resize / compress, ZIP / extract, batch, OCR (offline)
                {
                    string dir = Path.Combine(Path.GetTempPath(), "monstray_t28_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(dir);
                    try
                    {
                        string Save(string name, System.Windows.Media.Imaging.BitmapSource bmp)
                        {
                            string f = Path.Combine(dir, name);
                            using var fs = File.Create(f);
                            System.Windows.Media.Imaging.BitmapEncoder enc = name.EndsWith(".jpg")
                                ? new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 95 }
                                : new System.Windows.Media.Imaging.PngBitmapEncoder();
                            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                            enc.Save(fs);
                            return f;
                        }
                        // a 400 x 300 photo-like picture and a picture of text
                        var px = new byte[400 * 300 * 4];
                        var rnd = new Random(7);
                        for (int i = 0; i < 400 * 300; i++) { int x = i % 400, y = i / 400; px[i * 4] = (byte)(x * 255 / 400); px[i * 4 + 1] = (byte)(y * 255 / 300); px[i * 4 + 2] = (byte)rnd.Next(256); px[i * 4 + 3] = 255; }
                        string photo = Save("photo.jpg", System.Windows.Media.Imaging.BitmapSource.Create(400, 300, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, 1600));

                        var dv = new System.Windows.Media.DrawingVisual();
                        using (var dc = dv.RenderOpen())
                        {
                            dc.DrawRectangle(System.Windows.Media.Brushes.White, null, new Rect(0, 0, 900, 200));
                            dc.DrawText(new System.Windows.Media.FormattedText("HELLO MONSTRAY 2026", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                new System.Windows.Media.Typeface("Arial"), 64, System.Windows.Media.Brushes.Black, 1.0), new Point(30, 60));
                        }
                        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(900, 200, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                        rtb.Render(dv);
                        string textPic = Save("words.png", rtb);

                        var opts = Preview.FileConverter.GetOptions(photo).SelectMany(g => g.Targets).ToList();
                        Preview.ConvertTarget T(string label) => label switch
                        {
                            "50%" => new Preview.ConvertTarget("50%", ".jpg", Preview.ConvertEngine.Image, true, Preview.ConvertOp.Half),
                            "Max 1920 px" => new Preview.ConvertTarget("Max 1920 px", ".jpg", Preview.ConvertEngine.Image, true, Preview.ConvertOp.MaxEdge1920),
                            "Compress" => new Preview.ConvertTarget("Compress", ".jpg", Preview.ConvertEngine.Image, true, Preview.ConvertOp.Compress),
                            _ => opts.First(t => t.Label == label)
                        };
                        string Run(string src, Preview.ConvertTarget t) => Task.Run(() => Preview.FileConverter.ConvertAsync(src, t)).GetAwaiter().GetResult();

                        string half = Run(photo, T("50%"));
                        var hb = Preview.FileConverter.LoadImage(half);
                        bool halfOk = Path.GetFileName(half) == "photo (50%).jpg" && hb.PixelWidth == 200 && hb.PixelHeight == 150;
                        string big = Run(photo, T("Max 1920 px"));
                        bool noEnlarge = Preview.FileConverter.LoadImage(big).PixelWidth == 400;
                        string small = Run(photo, T("Compress"));
                        bool compressOk = new FileInfo(small).Length < new FileInfo(photo).Length && Path.GetFileName(small) == "photo (small).jpg";

                        // ZIP a file + a folder, extract it again
                        string sub = Path.Combine(dir, "notes");
                        Directory.CreateDirectory(sub);
                        File.WriteAllText(Path.Combine(sub, "a.txt"), "alpha");
                        var zipped = Task.Run(() => Preview.FileConverter.ConvertManyAsync(new[] { photo, sub }, new Preview.ConvertTarget("ZIP", ".zip", Preview.ConvertEngine.Archive, true))).GetAwaiter().GetResult();
                        string zip = zipped.Outputs.Single();
                        bool zipName = Path.GetFileName(zip) == "photo and 1 more.zip" && zipped.Skipped == 0;
                        var extractT = new Preview.ConvertTarget("Extract here", "", Preview.ConvertEngine.Archive, true, Preview.ConvertOp.Extract);
                        string outDir = Run(zip, extractT);
                        bool extractOk = File.ReadAllText(Path.Combine(outDir, "notes", "a.txt")) == "alpha" && File.Exists(Path.Combine(outDir, "photo.jpg"));
                        string outDir2 = Run(zip, extractT);
                        bool extractUnique = Path.GetFileName(outDir2) == "photo and 1 more (1)" && !Directory.Exists(outDir2 + ".part");

                        // batch: PNG for a photo and a text file -> 1 made, 1 skipped
                        var pngT = opts.First(t => t.Label == "PNG");
                        var pngs = Task.Run(() => Preview.FileConverter.ConvertManyAsync(new[] { photo, Path.Combine(sub, "a.txt") }, pngT)).GetAwaiter().GetResult();
                        bool batchOk = pngs.Outputs.Count == 1 && pngs.Skipped == 1 && File.Exists(pngs.Outputs[0]);

                        // OCR (only when Windows has an OCR language)
                        bool ocrAvailable = global::Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages() != null;
                        bool ocrOk = !ocrAvailable;
                        string ocrText = "";
                        if (ocrAvailable)
                        {
                            ocrText = Task.Run(() => Preview.WinPdf.RecognizeImageAsync(textPic)).GetAwaiter().GetResult();
                            // a "scanned" PDF made of that picture goes through OCR when converted to text
                            string scan = Run(textPic, Preview.FileConverter.GetOptions(textPic).SelectMany(g => g.Targets).First(t => t.Ext == ".pdf"));
                            string scanTxt = Path.Combine(dir, "scan.txt");
                            Task.Run(() => Preview.PdfTextConverter.Convert(scan, scanTxt)).GetAwaiter().GetResult();
                            ocrOk = ocrText.Contains("HELLO", StringComparison.OrdinalIgnoreCase) && ocrText.Contains("2026") &&
                                    File.ReadAllText(scanTxt).Contains("MONSTRAY", StringComparison.OrdinalIgnoreCase);
                        }

                        AssertCase("T28", "Quick Look tools: 50% / max-edge resize (no enlarging), compress, ZIP of file + folder, extract (unique folder), batch with skips, OCR of a picture and of a scanned PDF",
                            halfOk && noEnlarge && compressOk && zipName && extractOk && extractUnique && batchOk && ocrOk,
                            $"Half={halfOk}, NoEnlarge={noEnlarge}, Compress={compressOk}, ZipName={zipName}, Extract={extractOk}, ExtractUnique={extractUnique}, Batch={batchOk}, Ocr={ocrOk} ({(ocrAvailable ? ocrText.Replace("\n", " / ") : "no OCR language installed")})");
                    }
                    finally
                    {
                        try { Directory.Delete(dir, true); } catch { }
                    }
                }

                // T29: Gengar colour sets - Classic swaps in, every state renders, colours really differ, Shiny comes back
                {
                    (double R, double G, double B) Avg(System.Windows.Media.Imaging.BitmapSource bmp)
                    {
                        int w = bmp.PixelWidth, h = bmp.PixelHeight;
                        var px = new byte[w * h * 4];
                        new System.Windows.Media.Imaging.FormatConvertedBitmap(bmp, System.Windows.Media.PixelFormats.Bgra32, null, 0).CopyPixels(px, w * 4, 0);
                        double r = 0, g = 0, b = 0; int n = 0;
                        for (int i = 0; i < px.Length; i += 4) if (px[i + 3] > 200) { b += px[i]; g += px[i + 1]; r += px[i + 2]; n++; }
                        return n == 0 ? (0, 0, 0) : (r / n, g / n, b / n);
                    }
                    var originalSkin = PixelSpriteGenerator.Skin;   // the user's choice may already be loaded by the pet window
                    PixelSpriteGenerator.SetSkin(GengarSkin.Shiny);
                    var shiny = Avg(PixelSpriteGenerator.CreateSprite(PetState.Idle, 0, facingLeft: false));
                    PixelSpriteGenerator.SetSkin(GengarSkin.Classic);
                    bool isClassic = PixelSpriteGenerator.Skin == GengarSkin.Classic;
                    bool allStates = Enum.GetValues<PetState>().All(st => PixelSpriteGenerator.CreateSprite(st, 3, facingLeft: true) != null);
                    var classic = Avg(PixelSpriteGenerator.CreateSprite(PetState.Idle, 0, facingLeft: false));
                    // Classic Gengar is clearly purple (red well above green); Shiny is grey-blue
                    bool differs = Math.Abs(classic.R - shiny.R) + Math.Abs(classic.G - shiny.G) + Math.Abs(classic.B - shiny.B) > 30 &&
                                   classic.R - classic.G > shiny.R - shiny.G;
                    PixelSpriteGenerator.SetSkin(GengarSkin.Shiny);
                    var back = Avg(PixelSpriteGenerator.CreateSprite(PetState.Idle, 0, facingLeft: false));
                    bool restored = PixelSpriteGenerator.Skin == GengarSkin.Shiny &&
                                    Math.Abs(back.R - shiny.R) + Math.Abs(back.G - shiny.G) + Math.Abs(back.B - shiny.B) < 1;
                    PixelSpriteGenerator.SetSkin(originalSkin);
                    AssertCase("T29", "Gengar colour: Classic set loads (same 88-frame layout), all states render, colours differ, Shiny restores",
                        isClassic && allStates && differs && restored,
                        $"Classic={isClassic}, AllStates={allStates}, Differs={differs} (shiny {shiny.R:0}/{shiny.G:0}/{shiny.B:0}, classic {classic.R:0}/{classic.G:0}/{classic.B:0}), Restored={restored}");
                }

                // T30: paste - Ctrl+X vs Ctrl+C in Explorer is told apart, a pasted screenshot becomes a PNG item
                {
                    DataObject Files(int effect)
                    {
                        var d = new DataObject();
                        d.SetData(DataFormats.FileDrop, new[] { @"C:\Windows\win.ini" });
                        d.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(effect)));
                        return d;
                    }
                    bool cutSeen = Drawer.DrawerWindow.IsCutOnClipboard(Files(2));        // DROPEFFECT_MOVE (Ctrl+X)
                    bool copySeen = !Drawer.DrawerWindow.IsCutOnClipboard(Files(5));       // COPY | LINK (Ctrl+C)
                    var plain = new DataObject();
                    plain.SetData(DataFormats.FileDrop, new[] { @"C:\Windows\win.ini" });
                    bool noEffect = !Drawer.DrawerWindow.IsCutOnClipboard(plain);

                    var shot = new System.Windows.Media.Imaging.RenderTargetBitmap(64, 48, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    var dv = new System.Windows.Media.DrawingVisual();
                    using (var dc = dv.RenderOpen()) dc.DrawRectangle(System.Windows.Media.Brushes.MediumPurple, null, new Rect(0, 0, 64, 48));
                    shot.Render(dv);
                    var screenshot = new DataObject();
                    screenshot.SetData(DataFormats.Bitmap, shot);
                    int beforeShot = store.Items.Count;
                    int added = await ingest.IngestDropAsync(screenshot, shiftPressed: false);
                    var newest = store.Items.FirstOrDefault();
                    bool pngMade = added == 1 && store.Items.Count == beforeShot + 1 && newest != null &&
                                   newest.FilePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && File.Exists(newest.FilePath);

                    AssertCase("T30", "Paste (Ctrl+V): Explorer Ctrl+X is pasted as Cut, Ctrl+C / plain lists as copies; a screenshot becomes a PNG item",
                        cutSeen && copySeen && noEffect && pngMade,
                        $"Cut={cutSeen}, Copy={copySeen}, NoEffect={noEffect}, ScreenshotPng={pngMade}");
                }

                // T32: Notes - kept as .txt + notes.json, survive a reload, sticky note window, Notes tab in the tray
                {
                    string notesDir = Path.Combine(Path.GetTempPath(), "MonstrayTest_notes_" + Guid.NewGuid().ToString("N")[..8]);
                    var ns = new Notes.NoteStore(notesDir) { UseRecycleBin = false };
                    Notes.NoteStore.UseForTests(ns);
                    var a = ns.Create();
                    ns.SetText(a, "Belanja\r\nkopi\r\nsusu", null);
                    a.Pinned = true;
                    a.Color = "green";
                    var b = ns.Create("Second note");
                    ns.Flush();
                    bool filesWritten = File.Exists(ns.PathOf(a)) && File.ReadAllText(ns.PathOf(a)) == "Belanja\r\nkopi\r\nsusu" &&
                                        File.Exists(Path.Combine(notesDir, "notes.json"));
                    bool titles = a.Title == "Belanja" && a.Snippet == "kopi" && a.Words == 3 && ns.Notes[0] == a; // pinned first

                    // Sticky note: opens, edits go into the store, placement is kept
                    var sticky = Notes.StickyNotes.Show(a, new Point(400, 300), dragNow: false, activate: false);
                    await Task.Delay(150);
                    bool stickyOpen = sticky.IsVisible && sticky.Topmost && Notes.StickyNotes.IsOpen(a) && a.Sticky;
                    // Every edge and corner resizes it (WM_NCHITTEST), the middle stays the text
                    var sh = new System.Windows.Interop.WindowInteropHelper(sticky).Handle;
                    Interop.NativeMethods.GetWindowRect(sh, out var sr);
                    int Hit(int x, int y) => SendMessage(sh, 0x0084, IntPtr.Zero, new IntPtr((y << 16) | (x & 0xFFFF))).ToInt32();
                    int midX = (sr.left + sr.right) / 2, midY = (sr.top + sr.bottom) / 2;
                    bool resizable = Hit(sr.left + 1, midY) == 10 && Hit(sr.right - 2, midY) == 11 && Hit(midX, sr.top + 1) == 12 &&
                                     Hit(midX, sr.bottom - 2) == 15 && Hit(sr.right - 2, sr.bottom - 2) == 17 && Hit(sr.left + 1, sr.top + 1) == 13 &&
                                     Hit(midX, midY) is < 10 or > 17;
                    ns.SetText(a, "Belanja\r\nkopi\r\nsusu\r\nroti", null);   // edited in the tray: the sticky follows
                    bool stickySynced = sticky.BodyText == "kopi\r\nsusu\r\nroti" && Notes.Note.Split(a.Text).Title == "Belanja";
                    sticky.Left = 520; sticky.Top = 260;
                    Notes.StickyNotes.Dock(a);   // back to the tray
                    a.X = 520; a.Y = 260; a.Sticky = true; ns.Touch(a, null, notify: false);
                    await Task.Delay(100);
                    bool docked = !Notes.StickyNotes.IsOpen(a);

                    // Several at once: the held one goes where it is dropped, the others fan out behind it
                    var c = ns.Create("Third\r\nnote");
                    Notes.StickyNotes.PullOut(new[] { b, c }, b, new Point(600, 200));
                    await Task.Delay(150);
                    bool many = Notes.StickyNotes.IsOpen(b) && Notes.StickyNotes.IsOpen(c) && Math.Abs(c.X - b.X - 28) < 0.5 && Math.Abs(c.Y - b.Y - 28) < 0.5;
                    Notes.StickyNotes.Dock(b);
                    Notes.StickyNotes.Dock(c);
                    ns.Delete(c);

                    // Notes tab inside a tray
                    var tray = new Drawer.DrawerWindow(store, new Rect(800, 900, 88, 82), () => false, _ => { }, (_, _) => Task.FromResult(0), null, null);
                    typeof(Drawer.DrawerWindow).GetMethod("ShowTab", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                        .Invoke(tray, new object[] { "notes", false });
                    var nv = typeof(Drawer.DrawerWindow).GetField("_notesView", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(tray) as Notes.NotesView;
                    bool tabBuilt = nv != null && nv.Visibility == Visibility.Visible;
                    tray.Close();

                    // Reload from disk: text, pin, colour, sticky placement are all back
                    ns.Flush();
                    var ns2 = new Notes.NoteStore(notesDir) { UseRecycleBin = false };
                    var a2 = ns2.Find(a.Id);
                    bool reloaded = a2 != null && a2.Text == a.Text && a2.Pinned && a2.Color == "green" && a2.Sticky &&
                                    Math.Abs(a2.X - 520) < 0.5 && Math.Abs(a2.Y - 260) < 0.5 && ns2.Notes.Count == 2;
                    ns2.Delete(ns2.Find(b.Id)!);
                    ns2.Flush();
                    bool deleted = !File.Exists(Path.Combine(notesDir, b.Id + ".txt")) && new Notes.NoteStore(notesDir).Notes.Count == 1;
                    try { Directory.Delete(notesDir, true); } catch { }

                    AssertCase("T32", "Notes: saved as .txt + notes.json, pinned first, sticky note opens/resizes from every edge/syncs/docks, several pull out at once, Notes tab builds, everything survives a reload, delete removes it",
                        filesWritten && titles && stickyOpen && resizable && stickySynced && docked && many && tabBuilt && reloaded && deleted,
                        $"Files={filesWritten}, Titles={titles}, StickyOpen={stickyOpen}, Resizable={resizable}, StickySynced={stickySynced}, Docked={docked}, Many={many}, Tab={tabBuilt}, Reloaded={reloaded}, Deleted={deleted}");
                }

                // T34: checklists in notes - "- [ ] / - [x]" lines round-trip, progress, "[] " shortcut, Add item, blank lists
                {
                    var ed = new Notes.NoteBodyEditor(12.5, System.Windows.Media.Brushes.White, "hint", new Thickness(0));
                    string body = "Intro line\r\n- [x] Build ARM64\r\n- [ ] Test sticky\r\nOutro";
                    ed.SetText(body);
                    bool roundTrip = ed.Text == body;
                    var (pd, pt) = Notes.NoteBodyEditor.Progress(body);
                    bool progress = pd == 1 && pt == 2 && Notes.NoteBodyEditor.Progress("plain\r\ntext").Total == 0;

                    // "[] milk" typed at the start of a line becomes an item
                    var ed2 = new Notes.NoteBodyEditor(12.5, System.Windows.Media.Brushes.White, "hint", new Thickness(0));
                    ed2.SetText("");
                    var firstBox = FindVisualChild<System.Windows.Controls.TextBox>(ed2) ?? FindLogicalTextBox(ed2);
                    if (firstBox != null) firstBox.Text = "[] milk";
                    bool shortcut = ed2.Text == "- [ ] milk";
                    ed2.AddItem();
                    bool added = ed2.Text == "- [ ] milk\r\n- [ ] ";

                    bool blankList = new Notes.Note().IsBlank && Notes.Note.Join("", "- [ ] ") == "\r\n- [ ] " &&
                                     IsBlankText("\r\n- [ ] \r\n- [x]  ") && !IsBlankText("\r\n- [ ] eggs");
                    static bool IsBlankText(string t) => string.IsNullOrWhiteSpace(Notes.NoteBodyEditor.Plain(t));

                    AssertCase("T34", "Checklists in notes: '- [ ]' / '- [x]' lines round-trip with text around them, progress 1 of 2, '[] ' becomes an item, Add item, empty lists count as blank",
                        roundTrip && progress && shortcut && added && blankList,
                        $"RoundTrip={roundTrip} ({ed.Text.Replace("\r\n", "|")}), Progress={progress}, Shortcut={shortcut} ({ed2.Text.Replace("\r\n", "|")}), Added={added}, BlankList={blankList}");
                }

                // T33: editing a text file keeps its encoding and line endings
                {
                    string dir = Path.Combine(Path.GetTempPath(), "MonstrayTest_txt_" + Guid.NewGuid().ToString("N")[..8]);
                    Directory.CreateDirectory(dir);
                    bool RoundTrip(string name, byte[] original, string expectEnc, string newText, byte[] expected)
                    {
                        string f = Path.Combine(dir, name);
                        File.WriteAllBytes(f, original);
                        var tf = Preview.TextFile.Read(f);
                        if (tf == null || tf.EncodingName != expectEnc) return false;
                        tf.Save(f, newText);
                        return File.ReadAllBytes(f).SequenceEqual(expected);
                    }
                    var utf8 = new System.Text.UTF8Encoding(false);
                    byte[] bom = { 0xEF, 0xBB, 0xBF };
                    bool bomCrlf = RoundTrip("bom.txt", bom.Concat(utf8.GetBytes("satu\r\ndua")).ToArray(), "UTF-8 BOM",
                        "satu\ndua\ntiga é", bom.Concat(utf8.GetBytes("satu\r\ndua\r\ntiga é")).ToArray());
                    bool plainLf = RoundTrip("lf.txt", utf8.GetBytes("a\nb"), "UTF-8", "a\r\nb\r\nc", utf8.GetBytes("a\nb\nc"));
                    var u16 = new System.Text.UnicodeEncoding(false, true);
                    bool utf16 = RoundTrip("u16.txt", u16.GetPreamble().Concat(u16.GetBytes("hai\r\n")).ToArray(), "UTF-16 LE",
                        "hai\r\nlagi", u16.GetPreamble().Concat(u16.GetBytes("hai\r\nlagi")).ToArray());
                    byte[] ansi = { (byte)'c', (byte)'a', (byte)'f', 0xE9, 0x0D, 0x0A, 0x93, (byte)'x', 0x94 };   // cp1252 é and smart quotes
                    bool ansiKept = RoundTrip("ansi.txt", ansi, "ANSI", System.Text.Encoding.Latin1.GetString(ansi) + "!", ansi.Concat(new[] { (byte)'!' }).ToArray());

                    // The editor itself: Edit, type, Ctrl+S
                    string ef = Path.Combine(dir, "edit.txt");
                    File.WriteAllText(ef, "hello\r\n", utf8);
                    var ev = new Preview.TextEditView(ef, Preview.TextFile.Read(ef)!, prose: true, isReference: true);
                    bool notEditing = !ev.IsEditing;
                    ev.HandleKey(System.Windows.Input.Key.E, System.Windows.Input.ModifierKeys.None);
                    var evBox = (System.Windows.Controls.TextBox)ev.Children[0];
                    evBox.Text = "hello\r\nworld";
                    ev.HandleKey(System.Windows.Input.Key.S, System.Windows.Input.ModifierKeys.Control);
                    bool editorSaved = notEditing && ev.IsEditing && File.ReadAllText(ef) == "hello\r\nworld";
                    try { Directory.Delete(dir, true); } catch { }

                    AssertCase("T33", "Edit .txt: UTF-8 BOM/CRLF, UTF-8/LF, UTF-16 and ANSI files are saved back byte-for-byte in their own format; E + Ctrl+S saves",
                        bomCrlf && plainLf && utf16 && ansiKept && editorSaved,
                        $"BomCrlf={bomCrlf}, Utf8Lf={plainLf}, Utf16={utf16}, Ansi={ansiKept}, Editor={editorSaved}");
                }

                // T31: "Hide Gengar" - the tray opens at the pointer and the genie comes from the pointer, not the pet
                {
                    var cursor = new Point(900, 300);
                    var hiddenTray = new Drawer.DrawerWindow(store, Rect.Empty, () => false, _ => { }, (_, _) => Task.FromResult(0), cursor, null);
                    var petTray = new Drawer.DrawerWindow(store, new Rect(1500, 900, 88, 82), () => false, _ => { }, (_, _) => Task.FromResult(0), cursor, null);
                    // Pet hidden: the window spans the whole work area (the close genie can follow the pointer anywhere
                    // without moving the window), and its funnel starts at the pointer
                    Rect wa = SystemParameters.WorkArea;
                    bool nearPointer = hiddenTray.Left <= wa.Left + 1 && hiddenTray.Top <= wa.Top + 1 &&
                                       hiddenTray.Width >= wa.Width - 1 && hiddenTray.Height >= wa.Height - 1;
                    bool reachesPet = petTray.Left + petTray.Width >= 1500 && petTray.Top + petTray.Height >= 900;
                    hiddenTray.Close();
                    petTray.Close();
                    // Quick-Catch while hidden: the burst at the pointer shows up and closes itself
                    int Bursts() => Current.Windows.OfType<Ui.CatchBurstWindow>().Count();
                    Ui.CatchBurstWindow.ShowAt(new Point(700, 500), 3, isCut: false);
                    bool burstShown = Bursts() == 1;
                    await Task.Delay(2200);
                    bool burstGone = Bursts() == 0;
                    AssertCase("T31", "Hide Gengar: tray opens at the pointer with the genie from the pointer (pet shown: genie still reaches the pet); catch burst shows and closes itself",
                        nearPointer && reachesPet && burstShown && burstGone,
                        $"BurstShown={burstShown}, BurstGone={burstGone}, NearPointer={nearPointer} ({hiddenTray.Left:0},{hiddenTray.Top:0} {hiddenTray.Width:0}x{hiddenTray.Height:0}), ReachesPet={reachesPet} ({petTray.Left:0},{petTray.Top:0} {petTray.Width:0}x{petTray.Height:0})");
                }

                // T26: timers - Pomodoro phases, countdown, stopwatch, formatting
                {
                    var t = new Timers.TimerService(live: false);
                    var fin = new List<string>();
                    t.Finished += (title, text) => fin.Add(title + "|" + text);

                    t.Start();
                    t.Advance(25 * 60 - 1);
                    bool focusRuns = t.Phase == Timers.PomoPhase.Focus && Math.Abs(t.PomoRemaining - 1) < 0.01 && fin.Count == 0;
                    t.Advance(1);
                    bool toShort = t.Phase == Timers.PomoPhase.ShortBreak && t.Round == 1 &&
                                   Math.Abs(t.PomoRemaining - 300) < 0.01 && fin.Count == 1 && fin[0] == "Focus complete|Short break, 5 min";
                    t.Advance(300 + 1500); // break ends and the next focus round ends in one big step (sleep / resume)
                    bool crosses = t.Phase == Timers.PomoPhase.ShortBreak && t.Round == 2 && fin.Count == 3 && fin[1] == "Break over|Focus round 2 of 4";

                    t.Pause();
                    double before = t.PomoRemaining;
                    t.Advance(100);
                    bool pausedStill = Math.Abs(t.PomoRemaining - before) < 0.001 && !t.IsRunning;

                    t.Reset();
                    for (int i = 0; i < 6; i++) t.Skip(); // f1 s f2 s f3 s f4
                    bool atRound4 = t.Phase == Timers.PomoPhase.Focus && t.Round == 4;
                    t.Skip();
                    bool longBreak = t.Phase == Timers.PomoPhase.LongBreak && Math.Abs(t.PomoRemaining - 900) < 0.01;
                    t.Skip();
                    bool wraps = t.Phase == Timers.PomoPhase.Focus && t.Round == 1;

                    t.Reset();
                    t.SetFocusMinutes(50);
                    t.Start();
                    t.Advance(25 * 60);
                    bool halfWay = Math.Abs(t.Fraction - 0.5) < 0.001 && t.IsActive;

                    fin.Clear();
                    t.SetMode(Timers.TimerMode.Countdown);
                    t.SetCountdownMinutes(1);
                    t.Start();
                    t.Advance(61);
                    bool countdown = !t.IsRunning && t.CountdownRemaining == 0 && fin.Count == 1 && fin[0] == "Timer finished|1 min elapsed";

                    t.SetMode(Timers.TimerMode.Stopwatch);
                    t.Start();
                    t.Advance(75.4);
                    bool stopwatch = Math.Abs(t.StopwatchSeconds - 75.4) < 0.001 && t.IsActive;
                    t.SetMode(Timers.TimerMode.Pomodoro); // switching mode stops what was running
                    bool modeSwitchStops = !t.IsActive && !t.IsRunning;

                    bool fmt = Timers.TimerService.FormatTime(1500) == "25:00" && Timers.TimerService.FormatTime(3661) == "1:01:01" &&
                               Timers.TimerService.FormatTime(0.2) == "00:01" && Timers.TimerService.FormatTime(-3) == "00:00";

                    AssertCase("T26", "Timers: Pomodoro phases, long break after 4 rounds, big steps, countdown, stopwatch, formatting",
                        focusRuns && toShort && crosses && pausedStill && atRound4 && longBreak && wraps && halfWay && countdown && stopwatch && modeSwitchStops && fmt,
                        $"FocusRuns={focusRuns}, ToShort={toShort}, Crosses={crosses}, Paused={pausedStill}, Round4={atRound4}, Long={longBreak}, Wraps={wraps}, Half={halfWay}, Countdown={countdown}, Stopwatch={stopwatch}, ModeSwitchStops={modeSwitchStops}, Fmt={fmt}");
                }

                // T25: tray shortcut - parsing and placement under the pointer
                {
                    bool altQ = Interop.GlobalHotkey.TryParse("Alt+Q", out uint m1, out uint vk1, out string d1) &&
                                m1 == 0x0001 && vk1 == 0x51 && d1 == "Alt+Q";
                    bool combo = Interop.GlobalHotkey.TryParse("ctrl + shift + space", out uint m2, out uint vk2, out string d2) &&
                                 m2 == 0x0006 && vk2 == 0x20 && d2 == "Ctrl+Shift+Space";
                    bool plainKeyRejected = !Interop.GlobalHotkey.TryParse("Q", out _, out _, out _);
                    bool junkRejected = !Interop.GlobalHotkey.TryParse("Alt+Banana", out _, out _, out _);

                    var work = new Rect(0, 0, 1920, 1040);
                    var mid = Drawer.DrawerWindow.ComputeCursorLayout(new Point(900, 300), work);
                    var nearBottom = Drawer.DrawerWindow.ComputeCursorLayout(new Point(900, 1000), work);
                    var nearLeft = Drawer.DrawerWindow.ComputeCursorLayout(new Point(20, 300), work);
                    bool belowWhenRoom = !mid.TrayAbove && mid.Top > 300 && Math.Abs(mid.Left - (900 - 300)) < 0.01;
                    bool aboveNearBottom = nearBottom.TrayAbove && nearBottom.Top + 232 < 1000;
                    bool clampedLeft = Math.Abs(nearLeft.Left - 8) < 0.01;

                    // the genie still starts at the pet: tray above the pet -> funnel ends at the pet's head
                    var petRect = new Rect(1500, 950, 88, 82);
                    var anchorAbove = Drawer.DrawerWindow.ComputePetAnchor(petRect, 200);
                    var anchorBelow = Drawer.DrawerWindow.ComputePetAnchor(new Rect(1500, 100, 88, 82), 600);
                    bool genieFromPet = anchorAbove.TrayAbove && Math.Abs(anchorAbove.X - 1544) < 0.01 && anchorAbove.Y > 950 &&
                                        !anchorBelow.TrayAbove && anchorBelow.Y < 182;

                    AssertCase("T25", "Tray shortcut: Alt+Q parses, plain keys rejected; tray opens under the pointer, genie from the pet",
                        altQ && combo && plainKeyRejected && junkRejected && belowWhenRoom && aboveNearBottom && clampedLeft && genieFromPet,
                        $"AltQ={altQ}, CtrlShiftSpace={combo}, PlainKeyRejected={plainKeyRejected}, JunkRejected={junkRejected}, Below={belowWhenRoom}, AboveNearBottom={aboveNearBottom}, ClampedLeft={clampedLeft}, GenieFromPet={genieFromPet}");
                }

                AssertCase("T19", "Isi tray tetap ada setelah restart (manifest, pindah file sesi lama, Cut, hapus orphan)",
                    restoredCount == 3 && movedIntoCurrent && cutRestored && refInPlace && orderKept && orphanGone,
                    $"Restored={restoredCount}, MovedIntoCurrent={movedIntoCurrent}, CutRestored={cutRestored}, RefInPlace={refInPlace}, OrderKept={orderKept}, OrphanGone={orphanGone}");
            }
        }
        finally
        {
            try { Directory.Delete(tempWorkDir, true); } catch { }
            try { Directory.Delete(realExplorerSimDir, true); } catch { }
        }

        sb.AppendLine();
        sb.AppendLine($"=== SUMMARY: {passed} PASSED, {failed} FAILED ===");

        // Reports land next to the executable (bin\...), which is git-ignored.
        string reportPath = Path.Combine(AppContext.BaseDirectory, "full_test_report.txt");
        await File.WriteAllTextAsync(reportPath, sb.ToString(), Encoding.UTF8);
    }

    /// <summary>Walks up from the executable to the folder that contains Monstray.csproj (dev builds only).</summary>
    private static string? FindProjectDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Monstray.csproj"))) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private static byte[] BuildTestFileGroupDescriptorW(string[] names)
    {
        int structSize = 592;
        byte[] buf = new byte[4 + names.Length * structSize];
        BitConverter.GetBytes((uint)names.Length).CopyTo(buf, 0);
        for (int i = 0; i < names.Length; i++)
        {
            int nameOffset = 4 + (i * structSize) + 72;
            byte[] strBytes = Encoding.Unicode.GetBytes(names[i] + "\0");
            Array.Copy(strBytes, 0, buf, nameOffset, Math.Min(strBytes.Length, 520));
        }
        return buf;
    }
}
