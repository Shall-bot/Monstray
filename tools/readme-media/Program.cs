using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Monstray;
using Monstray.Basket;
using Monstray.Drawer;
using Monstray.Drop;
using Monstray.Notes;
using Monstray.Pet;

// Renders the README media from the real Monstray windows. Nothing is captured from the screen: every
// visible Monstray window is drawn (in z-order) over a generated wallpaper, so the pictures never show
// the desktop or files of whoever runs it. Sample files and notes live in a temp folder.
//
//   MonstrayReadmeMedia <outDir> [probe]
//
// Writes readme_*.png plus demo.raw/demo.txt (raw BGRA frames at a fixed rate; ffmpeg turns them into the GIF,
// see make.ps1).
public static class Program
{
    static string _out = "", _work = "";
    static readonly List<string> Log = new();

    [STAThread]
    public static void Main(string[] args)
    {
        _out = Path.GetFullPath(args.Length > 0 ? args[0] : ".");
        bool probe = args.Length > 1 && args[1] == "probe";
        Directory.CreateDirectory(_out);
        _work = Path.Combine(Path.GetTempPath(), "MonstrayReadme_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_work);

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try { await Run(probe); }
            catch (Exception ex) { Log.Add("CRASH " + ex); }
            File.WriteAllLines(Path.Combine(_out, "readme_media_log.txt"), Log);
            try { Directory.Delete(_work, true); } catch { }
            app.Shutdown();
        };
        app.Run();
    }

    static Task Wait(int ms) => Task.Delay(ms);

    static async Task Run(bool probe)
    {
        // ---- isolated data ------------------------------------------------------------------
        var notes = new NoteStore(Path.Combine(_work, "notes")) { UseRecycleBin = false };
        NoteStore.UseForTests(notes);
        var launch = notes.Create();
        notes.SetText(launch, Note.Join("Launch checklist", string.Join("\r\n",
            "- [x] Record the demo GIF", "- [x] Write release notes", "- [x] Build x64 + ARM64", "- [ ] Tag v1.2.0", "- [ ] Share the link")), null);
        launch.Pinned = true;
        launch.Color = "green";
        var ideas = notes.Create();
        notes.SetText(ideas, Note.Join("Ideas", "Ghost trail when Gengar runs\r\nSeasonal hats?\r\nDrop a folder to zip it"), null);
        ideas.Color = "purple";
        var meeting = notes.Create();
        notes.SetText(meeting, Note.Join("Design review", "Glass tray feels right.\r\nKeep the genie under 300 ms."), null);
        var groceries = notes.Create();
        notes.SetText(groceries, Note.Join("Groceries", "- [ ] Coffee beans\r\n- [x] Oat milk\r\n- [ ] Bread"), null);
        groceries.Color = "yellow";

        string[] files = MakeSampleFiles(Path.Combine(_work, "samples"));

        var session = new SessionManager();
        Directory.CreateDirectory(session.CurrentSessionDir);
        var store = new BasketStore();
        var ingest = new IngestService(session, store);
        var timer = new Monstray.Timers.TimerService();

        Monstray.Ui.Motion.Low = false;
        var pet = new PetWindow(session, store, ingest, timer, timerSound: false);
        pet.Show();
        pet.SetPetHidden(false);
        pet.SetUserPaused(true);
        pet.SetUserYOffset(0, persist: false);
        var work = SystemParameters.WorkArea;
        pet.Left = work.Left + work.Width * 0.62;
        await Wait(600);

        var rec = new Recorder();

        if (probe)
        {
            await Ingest(ingest, files);
            pet.ToggleDrawer();
            await Wait(1500);
            foreach (Window w in Application.Current.Windows)
                Log.Add($"{w.GetType().Name} vis={w.IsVisible} L={w.Left:0} T={w.Top:0} W={w.ActualWidth:0} H={w.ActualHeight:0} op={w.Opacity}");
            Log.Add($"work={work} screen={SystemParameters.PrimaryScreenWidth}x{SystemParameters.PrimaryScreenHeight}");
            rec.Crop = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
            rec.SavePng(Path.Combine(_out, "probe.png"), 1);
            return;
        }

        // ---- the demo GIF -------------------------------------------------------------------------
        // Measure where the open tray lands, so the crop holds both the pet and the tray.
        pet.ToggleDrawer();
        await Wait(1200);
        var drawer = ActiveDrawer(pet)!;
        Rect trayRect = new(drawer.Left, drawer.Top, drawer.ActualWidth, drawer.ActualHeight);
        pet.ToggleDrawer();
        await Wait(1200);
        Log.Add($"tray={trayRect} pet=({pet.Left:0},{pet.Top:0})");

        double screenH = SystemParameters.PrimaryScreenHeight;
        double cropW = 1000, cropH = screenH - trayRect.Top + 40;
        double cx = trayRect.Left + trayRect.Width / 2 - 150;   // leave room on the left for a sticky note
        rec.Crop = new Rect(Math.Max(0, cx - cropW / 2), screenH - cropH, cropW, cropH);
        Log.Add($"crop={rec.Crop}");

        rec.Start(Path.Combine(_out, "demo.raw"), fps: 20, scale: 1);
        await Wait(1300);                                   // idle Gengar on the taskbar
        await Ingest(ingest, files);                         // files dropped on the pet
        pet.OnQuickCatchTriggered(files.Length, false);
        await Wait(1700);
        pet.ToggleDrawer();                                  // genie out of the pet
        await Wait(2600);
        drawer = ActiveDrawer(pet)!;
        ShowTab(drawer, "notes");
        await Wait(2300);
        Sticky(launch, rec.Crop.Left + 36, rec.Crop.Top + 28);
        await Wait(1600);
        Close(pet);                                          // back into the pet (pulling a note out may already have)
        await Wait(2400);
        rec.Stop();
        await Wait(300);
        File.WriteAllText(Path.Combine(_out, "demo.txt"), $"{rec.PixelWidth} {rec.PixelHeight} 20");
        StickyNotes.Dock(launch);
        await Wait(400);

        // ---- screenshots ----------------------------------------------------------------------------
        const double shot = 2;
        var shotCrop = new Rect(trayRect.Left - 30, trayRect.Top - 30, trayRect.Width + 60, screenH - trayRect.Top + 30);
        rec.Crop = shotCrop;

        Close(pet);
        await Wait(800);
        pet.ToggleDrawer();
        await Wait(1600);
        drawer = ActiveDrawer(pet)!;
        rec.SavePng(Path.Combine(_out, "readme_tray.png"), shot);

        ShowTab(drawer, "notes");
        await Wait(900);
        rec.SavePng(Path.Combine(_out, "readme_notes.png"), shot);

        ShowTab(drawer, "timer");
        timer.Start();
        await Wait(2300);
        rec.SavePng(Path.Combine(_out, "readme_timer.png"), shot);
        timer.Pause();
        ShowTab(drawer, "files");
        Close(pet);
        await Wait(1200);

        // Sticky notes on the desktop next to the pet
        Sticky(launch, trayRect.Left + 60, trayRect.Top + 40);
        Sticky(groceries, trayRect.Left + 400, trayRect.Top + 70);
        await Wait(900);
        var stickyCrop = new Rect(trayRect.Left - 10, trayRect.Top + 20, trayRect.Width + 40, screenH - trayRect.Top - 20);
        rec.Crop = stickyCrop;
        rec.SavePng(Path.Combine(_out, "readme_sticky.png"), shot);
        StickyNotes.Dock(launch);
        StickyNotes.Dock(groceries);

        session.CleanupCurrentSession();
    }

    static DrawerWindow? ActiveDrawer(PetWindow pet) =>
        typeof(PetWindow).GetField("_activeDrawer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pet) as DrawerWindow;

    static void ShowTab(DrawerWindow d, string tab) =>
        typeof(DrawerWindow).GetMethod("ShowTab", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(d, new object[] { tab, false });

    static void Close(PetWindow pet)
    {
        if (ActiveDrawer(pet) != null) pet.ToggleDrawer();
    }

    /// <summary>Puts a note on the desktop as a sticky note at an exact spot (a real pull-out follows the mouse).</summary>
    static void Sticky(Note n, double left, double top)
    {
        n.X = left;
        n.Y = top;
        var w = StickyNotes.Show(n, null, dragNow: false, activate: false);
        w.Left = left;
        w.Top = top;
    }

    static async Task Ingest(IngestService ingest, string[] files)
    {
        var data = new DataObject();
        var list = new System.Collections.Specialized.StringCollection();
        list.AddRange(files);
        data.SetFileDropList(list);
        int n = await ingest.IngestDropAsync(data, shiftPressed: false);
        Log.Add($"ingested {n}");
    }

    // ---- sample files ------------------------------------------------------------------------------
    static string[] MakeSampleFiles(string dir)
    {
        Directory.CreateDirectory(dir);
        var list = new List<string>
        {
            Art(dir, "moodboard.png", Color.FromRgb(0x5B, 0x3F, 0xD9), Color.FromRgb(0x1F, 0xB5, 0xC9), 0),
            Art(dir, "hero-shot.jpg", Color.FromRgb(0x14, 0x2B, 0x5C), Color.FromRgb(0x8E, 0x6B, 0xF2), 1),
            Art(dir, "palette.png", Color.FromRgb(0x0E, 0x7C, 0x6B), Color.FromRgb(0xF2, 0xC9, 0x4C), 2),
            Art(dir, "night-sky.jpg", Color.FromRgb(0x0B, 0x12, 0x2E), Color.FromRgb(0x3E, 0x8E, 0xF7), 3),
        };
        string txt = Path.Combine(dir, "sync.txt");
        File.WriteAllText(txt, "Monstray sync\r\n- tray polish\r\n- notes tab\r\n");
        list.Add(txt);
        string zip = Path.Combine(dir, "assets.zip");
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Create)) z.CreateEntryFromFile(list[0], "moodboard.png");
        list.Add(zip);
        string csv = Path.Combine(dir, "budget.csv");
        File.WriteAllText(csv, "item,cost\r\ncoffee,4\r\n");
        list.Add(csv);
        // The tray shows the newest first: this order puts pictures and the zip in the first row.
        return new[] { list[4], list[6], list[0], list[3], list[5], list[2], list[1] };
    }

    static string Art(string dir, string name, Color a, Color b, int seed)
    {
        const int w = 640, h = 420;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(a, b, new Point(0, 0), new Point(1, 1)), null, new Rect(0, 0, w, h));
            var rnd = new Random(seed * 7 + 3);
            for (int i = 0; i < 7; i++)
            {
                var c = Color.FromArgb((byte)rnd.Next(40, 110), 255, 255, 255);
                double r = rnd.Next(30, 150);
                dc.DrawEllipse(new RadialGradientBrush(c, Colors.Transparent), null, new Point(rnd.Next(w), rnd.Next(h)), r, r);
            }
            if (seed == 2)
            {
                var sw = new[] { "#0E7C6B", "#1FB5C9", "#F2C94C", "#5B3FD9", "#E8E4F7" };
                for (int i = 0; i < sw.Length; i++)
                    dc.DrawRoundedRectangle(new SolidColorBrush((Color)ColorConverter.ConvertFromString(sw[i])), null, new Rect(60 + i * 106, 150, 90, 120), 14, 14);
            }
            if (seed == 3)
            {
                var rnd2 = new Random(9);
                for (int i = 0; i < 90; i++)
                    dc.DrawEllipse(Brushes.White, null, new Point(rnd2.Next(w), rnd2.Next(h)), rnd2.NextDouble() * 1.6 + 0.4, rnd2.NextDouble() * 1.6 + 0.4);
            }
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        BitmapEncoder enc = name.EndsWith(".jpg") ? new JpegBitmapEncoder { QualityLevel = 90 } : new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        string path = Path.Combine(dir, name);
        using var fs = File.Create(path);
        enc.Save(fs);
        return path;
    }
}

/// <summary>Draws every visible window of this app, in z-order, over a generated wallpaper and taskbar.</summary>
sealed class Recorder
{
    public Rect Crop;
    public int PixelWidth, PixelHeight;
    readonly Drawing _wallpaper = MakeWallpaper();
    DispatcherTimer? _tick;
    FileStream? _raw;
    readonly Stopwatch _clock = new();
    long _written;
    int _fps;
    double _scale;

    public BitmapSource Render(double scale)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-Crop.X, -Crop.Y));
            dc.DrawDrawing(_wallpaper);
            foreach (var w in WindowsBottomToTop())
            {
                var src = new RenderTargetBitmap((int)Math.Ceiling(w.ActualWidth * scale), (int)Math.Ceiling(w.ActualHeight * scale),
                    96 * scale, 96 * scale, PixelFormats.Pbgra32);
                src.Render(w);
                dc.PushOpacity(w.Opacity);
                dc.DrawImage(src, new Rect(w.Left, w.Top, w.ActualWidth, w.ActualHeight));
                dc.Pop();
            }
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap((int)Math.Round(Crop.Width * scale), (int)Math.Round(Crop.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    public void SavePng(string path, double scale)
    {
        var bmp = Render(scale);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    public void Start(string rawPath, int fps, double scale)
    {
        _fps = fps; _scale = scale; _written = 0;
        PixelWidth = (int)Math.Round(Crop.Width * scale);
        PixelHeight = (int)Math.Round(Crop.Height * scale);
        _raw = File.Create(rawPath);
        _clock.Restart();
        _tick = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(1000.0 / fps / 2) };
        _tick.Tick += (_, _) => Capture();
        _tick.Start();
    }

    void Capture()
    {
        long due = (long)(_clock.Elapsed.TotalSeconds * _fps) + 1;
        if (due <= _written) return;
        var bmp = Render(_scale);
        int stride = PixelWidth * 4;
        var px = new byte[stride * PixelHeight];
        bmp.CopyPixels(px, stride, 0);
        for (; _written < due; _written++) _raw!.Write(px);
    }

    public void Stop()
    {
        _tick?.Stop();
        Capture();
        _raw?.Dispose();
    }

    static IEnumerable<Window> WindowsBottomToTop()
    {
        var mine = new Dictionary<IntPtr, Window>();
        foreach (Window w in Application.Current.Windows)
        {
            if (!w.IsVisible || w.Opacity <= 0 || w.ActualWidth < 1) continue;
            mine[new WindowInteropHelper(w).Handle] = w;
        }
        var order = new List<Window>();
        for (IntPtr h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = GetWindow(h, 2 /* GW_HWNDNEXT */))
            if (mine.TryGetValue(h, out var w)) order.Add(w);
        order.Reverse();
        return order;
    }

    static Drawing MakeWallpaper()
    {
        double w = SystemParameters.PrimaryScreenWidth, h = SystemParameters.PrimaryScreenHeight;
        var work = SystemParameters.WorkArea;
        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x12, 0x0E, 0x24), Color.FromRgb(0x0A, 0x1C, 0x2E), new Point(0, 0), new Point(1, 1)), null, new Rect(0, 0, w, h));
            void Glow(double x, double y, double r, Color c) =>
                dc.DrawEllipse(new RadialGradientBrush(c, Color.FromArgb(0, c.R, c.G, c.B)), null, new Point(x, y), r, r);
            Glow(w * 0.30, h * 0.25, h * 0.55, Color.FromArgb(0x70, 0x5B, 0x3F, 0xD9));
            Glow(w * 0.78, h * 0.55, h * 0.60, Color.FromArgb(0x55, 0x16, 0x8C, 0xA8));
            Glow(w * 0.55, h * 0.95, h * 0.40, Color.FromArgb(0x40, 0x8E, 0x6B, 0xF2));
            // Taskbar: the pet walks on its top edge
            var bar = new Rect(0, work.Bottom, w, Math.Max(40, h - work.Bottom));
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0xEE, 0x1B, 0x1A, 0x26)), null, bar);
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), null, new Rect(0, work.Bottom, w, 1));
            var icon = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
            for (int i = -3; i <= 3; i++)
                dc.DrawRoundedRectangle(icon, null, new Rect(w / 2 + i * 44 - 14, bar.Top + bar.Height / 2 - 14, 28, 28), 6, 6);
        }
        g.Freeze();
        return g;
    }

    [DllImport("user32.dll")] static extern IntPtr GetTopWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
}
