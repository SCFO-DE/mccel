using System.Globalization;

namespace RawAccel.Terminal;

/// <summary>
/// The terminal UI: one screen, keyboard driven. Left: the page's settings as
/// "LABEL ....... &lt; VALUE &gt;" rows. Right: the curve (Braille) and a live
/// input log. The settings run from the moment the window opens; a change is sent
/// shortly after the last input. Closing the window leaves it running in the tray.
/// </summary>
public sealed class Ui
{
    private enum Page { Curve, Profiles, Devices, Tools, Settings }

    private const int StatusRow = 7, TabRow = 9, ListRow = 11;

    private static readonly string[] Logo = BuildLogo(Brand.Name.ToUpperInvariant());

    private readonly Engine engine;
    private readonly RawMouse mouse;
    private Page page = Page.Curve;
    private readonly Dictionary<Page, int> selected = Enum.GetValues<Page>().ToDictionary(p => p, _ => 1);
    private int scroll;
    private ChartMode chartMode = ChartMode.Sensitivity;
    private string? editBuffer;
    private bool editFresh;          // value still "selected": the first key replaces it
    private Page editPage;
    private int editIndex = -1;
    private int editRowY = -1, editX0, editX1;   // where the field is drawn (clicks inside keep typing)
    private string? command;   // ":" command bar text while it is open
    private readonly List<string> commandHistory = new();
    private int historyAt = -1;
    private long? dpiCounts;     // DPI check running: horizontal counts so far
    private Task? applying;          // driver write running in the background
    private Engine.ApplyJob? job;    // what it writes
    private bool started;            // our settings are in the driver
    private string? runError;        // why the newest settings are not
    private bool applyDue;           // something may have changed since the last write
    private Action whenDone = () => { };
    private Task<string?>? reading;  // asking the driver what it holds
    private DateTime readAt;
    private Engine.DriverState driver = Engine.DriverState.Unknown;
    private Task<Updater?>? updateCheck;
    private Updater? update;
    private bool help;
    private bool askSignIn;          // one-time "keep after a restart?" question
    private System.Diagnostics.Process? hzTest;   // the polling-rate test window (own process)
    private Task<string>? hzOutput;
    private static readonly string Spinner = "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏";
    private Screen? live;            // the console screen while running (for the APPLYING frame)
    private DateTime lastInputAt;
    private bool draftDirty;
    private string message = "";
    private DateTime messageUntil;
    private readonly LinkedList<RawMouse.Move> log = new();
    private double liveSpeed;
    private bool quit;
    private bool pendingCache;
    private DateTime pendingCheckedAt;

    // Click targets, rebuilt on every render: a span of cells and what it does.
    private readonly List<(int X, int Y, int W, Action Do)> hits = new();
    private int hoverX = -1, hoverY = -1;
    private int hoverRow = -1;

    private void Hit(int x, int y, int w, Action action) => hits.Add((x, y, w, action));

    public Ui(Engine engine, RawMouse mouse)
    {
        this.engine = engine;
        this.mouse = mouse;
        engine.Say = Say;
        engine.StartHzTest = StartHzTest;
        engine.MovedMice = mouse.MovedMice;
        engine.UpdateVersion = () => update?.Version;
        engine.InstallUpdate = InstallUpdate;
        engine.StartDpiCheck = () => { dpiCounts = 0; editBuffer = null; };
    }

    public void Say(string text)
    {
        message = text.ToUpperInvariant();
        messageUntil = DateTime.Now.AddSeconds(4);
    }

    // ------------------------------------------------------------------ loop

    public void Run(string? firstMessage, EventWaitHandle stop, EventWaitHandle incoming, string? trayProblem)
    {
        updateCheck = Updater.Check();
        if (firstMessage != null) Say(firstMessage);
        if (trayProblem != null) Say(trayProblem);
        var screen = new Screen(Console.WindowWidth, Console.WindowHeight);
        live = screen;
        Boot(screen);
        // Redraw only when something changed: a key, mouse movement, a status
        // change, a resize, or the footer message expiring. Idle costs nothing.
        bool dirty = true;
        bool hadMessage = false;
        // Opening means seeing it: minimized within the first ten seconds comes back, once.
        // Every minimize is logged with what was going on, because the cause is not known.
        var openedAt = DateTime.Now;
        bool restored = false, wasMinimized = false;
        applyDue = true;   // opening the app starts it
        var keysFrom = DateTime.Now.AddMilliseconds(1500);
        while (!quit)
        {
            bool minimized = Instance.OwnWindowMinimized();
            if (minimized && !wasMinimized)
            {
                double after = (DateTime.Now - openedAt).TotalSeconds;
                bool bringBack = !restored && after < 10;
                engine.Log($"window minimized {after:0.0} s after opening ({Instance.Surroundings()}){(bringBack ? ": restored" : "")}");
                if (bringBack) { restored = true; dirty = true; Instance.RestoreOwnWindow(); minimized = false; }
            }
            wasMinimized = minimized;
            if (stop.WaitOne(0)) { quit = true; break; }   // "Stop and quit" in the tray
            if (Console.WindowWidth != screen.Width || Console.WindowHeight != screen.Height)
            {
                screen.Resize(Console.WindowWidth, Console.WindowHeight);
                Console.Write("\x1b[2J");
                dirty = true;
            }
            foreach (var ev in Input.Poll())
            {
                // The window may have opened while the user was typing somewhere else:
                // those keys must never become settings.
                if (ev is ConsoleKeyInfo && DateTime.Now < keysFrom) { keysFrom = DateTime.Now.AddMilliseconds(400); continue; }
                if (ev is ConsoleKeyInfo key) { Key(key); dirty = true; }
                else if (ev is MouseInput m) dirty |= Mouse(m);
            }
            // Changes not sent yet go to draft.json half a second after the last input.
            if (draftDirty && DateTime.Now - lastInputAt > TimeSpan.FromMilliseconds(500))
            {
                draftDirty = false;
                engine.SaveDraft();
            }
            if (incoming.WaitOne(0)) { FromTray(); dirty = true; }
            dirty |= ApplyIfDue(DateTime.Now);
            dirty |= WatchDriver(DateTime.Now);
            if (updateCheck is { IsCompleted: true })
            {
                update = updateCheck.IsCompletedSuccessfully ? updateCheck.Result : null;
                updateCheck = null;
                dirty = true;
            }
            dirty |= Tick();
            if (hzTest != null && hzTest.HasExited) { FinishHzTest(); dirty = true; }
            if (applying != null)
            {
                dirty = true;   // spinner
                if (applying.IsCompleted) FinishApply(applying.Exception?.GetBaseException());
            }
            bool hasMessage = DateTime.Now < messageUntil;
            dirty |= hasMessage != hadMessage;
            hadMessage = hasMessage;
            if (dirty)
            {
                Render(screen);
                screen.Flush(Console.Out);
                dirty = false;
            }
            Thread.Sleep(16);
        }
        // Never leave a write behind: the tray stops the driver right after this.
        try { applying?.Wait(5000); } catch (AggregateException) { }
    }

    // ------------------------------------------------------------------ running

    /// <summary>Remembers that the user did something; the change goes out shortly after.</summary>
    private void Touched()
    {
        lastInputAt = DateTime.Now;
        draftDirty = true;
        applyDue = true;
    }

    /// <summary>
    /// Sends the settings when they changed and the user has stopped typing (never while a
    /// value or command is being typed). True when something was started.
    /// </summary>
    internal bool ApplyIfDue(DateTime now)
    {
        if (!applyDue || applying != null) return false;
        if (started && (editBuffer != null || command != null || dpiCounts != null)) return false;
        if (started && now - lastInputAt < TimeSpan.FromMilliseconds(600)) return false;
        applyDue = false;
        if (started && !engine.Pending) { runError = null; return true; }
        return ApplyNow();
    }

    /// <summary>The tray asks for a profile (command.txt: "use NAME").</summary>
    private void FromTray()
    {
        try
        {
            var text = File.ReadAllText(Path.Combine(Paths.DataDirectory, "command.txt")).Trim();
            if (!text.StartsWith("use ", StringComparison.Ordinal)) return;
            Say(engine.SelectProfile(text[4..]));
            applyDue = true;
            lastInputAt = DateTime.MinValue;
        }
        catch (Exception) { }
    }

    /// <summary>Every two seconds: what does the driver really hold? Read only.</summary>
    private bool WatchDriver(DateTime now)
    {
        if (reading is { IsCompleted: true })
        {
            var state = engine.Compare(reading.Result);
            reading = null;
            readAt = now.AddSeconds(2);
            // A write started meanwhile: the answer is about the past.
            if (applying != null || state == driver) return false;
            driver = state;
            return true;
        }
        if (reading == null && applying == null && started && now >= readAt) reading = Task.Run(engine.ReadDriver);
        return false;
    }

    private void InstallUpdate()
    {
        if (update == null) return;
        try
        {
            Say($"UPDATING TO {update.Version}");
            if (live != null) { Render(live); live.Flush(Console.Out); }
            update.InstallAfterExit(restart: true);
            Instance.Signal(Instance.TrayExitEvent);   // keeps running in the driver
            quit = true;
        }
        catch (Exception ex) { Say("UPDATE FAILED: " + ex.Message); }
    }

    private bool ApplyNow()
    {
        applyDue = false;
        if (applying != null) { applyDue = true; return false; }
        try { job = engine.Prepare(); }
        catch (Exception ex) { runError = ex.Message; return true; }
        var sending = job;
        Start(() => engine.Write(sending), () => Sent(sending));
        return true;
    }

    /// <summary>Driver work takes about a second; the window stays usable meanwhile.</summary>
    private void Start(Action work, Action done)
    {
        whenDone = done;
        if (live == null)
        {
            // Scripts and tests: no loop to wait in.
            try { work(); FinishApply(null); }
            catch (Exception ex) { FinishApply(ex); }
            return;
        }
        applying = Task.Run(work);
    }

    private void FinishApply(Exception? error)
    {
        applying = null;
        pendingCheckedAt = DateTime.MinValue;
        driver = Engine.DriverState.Unknown;
        readAt = DateTime.MinValue;
        if (error != null)
        {
            runError = error.Message;
            return;
        }
        runError = null;
        whenDone();
    }

    private void Sent(Engine.ApplyJob sent)
    {
        engine.Commit(sent);
        if (started) return;
        started = true;
        Say("RUNNING · CLOSE THIS WINDOW ANY TIME, IT STAYS IN THE TRAY");
        if (!SignIn.Enabled && !engine.SignInAsked) askSignIn = true;
    }

    /// <summary>A short start screen while the window settles (backend is already loaded).</summary>
    private void Boot(Screen s)
    {
        string[] steps = { "READING SETTINGS", "LOADING PROFILES", "SCANNING DEVICES", "READY" };
        for (int i = 0; i <= 20; i++)
        {
            s.Clear();
            int w = 34, x = Math.Max(0, (s.Width - w) / 2), y = Math.Max(0, s.Height / 2 - 3);
            s.Text(x, y, steps[Math.Min(i / 6, steps.Length - 1)] + "…", Style.Bright);
            s.Box(x, y + 1, w, 3, null, Style.Normal);
            int filled = (w - 4) * i / 20;
            for (int k = 0; k < filled; k += 2) s.Put(x + 2 + k, y + 2, '█', Style.Bright);
            string pct = $"{i * 5}% COMPLETE";
            s.Text(x + (w - pct.Length) / 2, y + 4, pct, Style.Normal);
            s.Flush(Console.Out);
            Thread.Sleep(18);
        }
        Console.Write("\x1b[2J");
        s.Resize(s.Width, s.Height);
    }

    /// <returns>True when the screen needs a redraw.</returns>
    private bool Tick()
    {
        bool changed = false;
        var m = mouse.Read();
        if (m is { } move)
        {
            liveSpeed = move.Speed;
            if (dpiCounts != null) dpiCounts += move.Dx;
            log.AddFirst(move);
            while (log.Count > 40) log.RemoveLast();
            changed = true;
        }
        else if (liveSpeed != 0)
        {
            liveSpeed = 0;
            changed = true;
        }

        if (DateTime.Now - pendingCheckedAt > TimeSpan.FromMilliseconds(750))
        {
            bool now = engine.Pending;
            changed |= now != pendingCache;
            pendingCache = now;
            pendingCheckedAt = DateTime.Now;
        }
        return changed;
    }

    // ------------------------------------------------------------------ items

    private List<Item> Items() => ItemsOf(page);

    private List<Item> ItemsOf(Page which) => which switch
    {
        Page.Curve => engine.CurveItems(),
        Page.Profiles => engine.ProfileItems(),
        Page.Devices => engine.DeviceItems(),
        Page.Tools => engine.ToolItems(),
        _ => engine.SettingsItems(Say),
    };

    private static bool Selectable(Item i) => !i.Header && (i.Step != null || i.Set != null || i.Activate != null);

    private void Move(List<Item> items, int dir)
    {
        int i = selected[page];
        for (int n = 0; n < items.Count; n++)
        {
            i = (i + dir + items.Count) % items.Count;
            if (Selectable(items[i])) { selected[page] = i; return; }
        }
    }

    internal void Press(ConsoleKeyInfo k) => Key(k);

    private void Key(ConsoleKeyInfo k)
    {
        Touched();
        if (askSignIn)
        {
            if (k.Key is ConsoleKey.Y or ConsoleKey.Enter) AnswerSignIn(true);
            else if (k.Key is ConsoleKey.N or ConsoleKey.Escape) AnswerSignIn(false);
            return;
        }
        if (help) { help = false; return; }

        // DPI check screen.
        if (dpiCounts != null)
        {
            if (k.Key == ConsoleKey.Enter) FinishDpiCheck();
            else if (k.Key == ConsoleKey.Escape) { dpiCounts = null; Say("DPI CHECK CANCELLED"); }
            else if (k.Key == ConsoleKey.R) dpiCounts = 0;
            return;
        }

        // Every key may change something: remember the profiles first (no-op when unchanged).
        engine.Checkpoint();

        // Command bar.
        if (command != null)
        {
            switch (k.Key)
            {
                case ConsoleKey.Enter:
                    var c = command;
                    command = null;
                    historyAt = -1;
                    if (c.Trim().Length > 0)
                    {
                        commandHistory.Remove(c.Trim());
                        commandHistory.Add(c.Trim());
                        if (commandHistory.Count > 50) commandHistory.RemoveAt(0);
                    }
                    RunCommand(c);
                    break;
                case ConsoleKey.UpArrow:
                    if (commandHistory.Count == 0) break;
                    historyAt = historyAt < 0 ? commandHistory.Count - 1 : Math.Max(0, historyAt - 1);
                    command = commandHistory[historyAt];
                    break;
                case ConsoleKey.DownArrow:
                    if (historyAt < 0) break;
                    historyAt++;
                    if (historyAt >= commandHistory.Count) { historyAt = -1; command = ""; }
                    else command = commandHistory[historyAt];
                    break;
                case ConsoleKey.Tab: command = Complete(command); break;
                case ConsoleKey.Escape: command = null; break;
                case ConsoleKey.Backspace: if (command.Length > 0) command = command[..^1]; else command = null; break;
                default:
                    if (!char.IsControl(k.KeyChar) && command.Length < 120) command += k.KeyChar;
                    break;
            }
            pendingCheckedAt = DateTime.MinValue;
            return;
        }

        var items = Items();
        if (!Selectable(items.ElementAtOrDefault(selected[page]) ?? Item.Section(""))) Move(items, 1);
        var item = items.ElementAtOrDefault(selected[page]);

        // On a row that takes a typed value, starting to type a number (or Backspace /
        // Delete) opens the field directly; no Enter or click needed first.
        bool ctrlDown = (k.Modifiers & ConsoleModifiers.Control) != 0;
        if (editBuffer == null && item?.Set != null && !ctrlDown
            && (char.IsDigit(k.KeyChar) || k.KeyChar is '.' or ',' or '-' || IsBackspace(k) || k.Key == ConsoleKey.Delete))
            BeginEdit(item);

        // Typing an exact value. The old value starts selected: typing replaces it,
        // Backspace / Delete clear it; after that Backspace removes one character.
        if (editBuffer != null)
        {
            if (IsBackspace(k))
            {
                if (editFresh || ctrlDown) editBuffer = "";
                else if (editBuffer.Length > 0) editBuffer = editBuffer[..^1];
                editFresh = false;
                return;
            }
            switch (k.Key)
            {
                case ConsoleKey.Enter: case ConsoleKey.Tab: CommitEdit(); break;
                case ConsoleKey.Escape: editBuffer = null; Say("CANCELLED"); break;
                case ConsoleKey.Delete: editBuffer = ""; editFresh = false; break;
                case ConsoleKey.LeftArrow: case ConsoleKey.RightArrow: case ConsoleKey.Home: case ConsoleKey.End:
                    editFresh = false;   // "deselect" and keep the text
                    break;
                default:
                    if (char.IsControl(k.KeyChar) || k.KeyChar == '\0')
                    {
                        // Unknown control key while typing: note it, so a keyboard that sends
                        // something unexpected shows up in logs\terminal.log.
                        engine.Log($"edit: ignored key {k.Key} (vk {(int)k.Key}) char 0x{(int)k.KeyChar:X2}");
                        break;
                    }
                    if (editFresh) { editBuffer = ""; editFresh = false; }
                    // German and other layouts type ',' on the number pad: take it as the decimal point.
                    char c = k.KeyChar == ',' ? '.' : k.KeyChar;
                    if (editBuffer.Length < 24) editBuffer += c;
                    break;
            }
            return;
        }

        if (k.KeyChar == ':' || k.KeyChar == '/') { command = ""; return; }
        if (k.KeyChar == '?' || k.Key == ConsoleKey.F1) { help = true; return; }
        if (k.KeyChar == '!' && update != null) { InstallUpdate(); return; }
        if (k.Key == ConsoleKey.Z && (k.Modifiers & ConsoleModifiers.Control) != 0) { DoUndo(); return; }

        switch (k.Key)
        {
            case ConsoleKey.U: DoUndo(); break;
            case ConsoleKey.C: Say(engine.CopyShareCode()); break;
            case ConsoleKey.V: Say(engine.PasteShareCode(null)); pendingCheckedAt = DateTime.MinValue; break;
            case ConsoleKey.UpArrow: case ConsoleKey.K: Move(items, -1); break;
            case ConsoleKey.DownArrow: case ConsoleKey.J: Move(items, 1); break;
            case ConsoleKey.LeftArrow: case ConsoleKey.H: Change(item, -1); break;
            case ConsoleKey.RightArrow: case ConsoleKey.L: Change(item, 1); break;
            case ConsoleKey.Enter:
                if (item?.Activate != null) { item.Activate(); pendingCheckedAt = DateTime.MinValue; }
                else if (item?.Set != null) BeginEdit(item);
                break;
            case ConsoleKey.Tab:
                page = (Page)(((int)page + ((k.Modifiers & ConsoleModifiers.Shift) != 0 ? 4 : 1)) % 5);
                scroll = 0;
                break;
            case ConsoleKey.D1 when !char.IsDigit(k.KeyChar):   // Shift+1 is "!"
            case ConsoleKey.D2 when !char.IsDigit(k.KeyChar): case ConsoleKey.D3 when !char.IsDigit(k.KeyChar):
            case ConsoleKey.D4 when !char.IsDigit(k.KeyChar): case ConsoleKey.D5 when !char.IsDigit(k.KeyChar):
                break;
            case ConsoleKey.D1: case ConsoleKey.D2: case ConsoleKey.D3: case ConsoleKey.D4: case ConsoleKey.D5:
                page = (Page)(k.Key - ConsoleKey.D1);
                scroll = 0;
                break;
            case ConsoleKey.M: chartMode = (ChartMode)(((int)chartMode + 1) % 3); break;
            case ConsoleKey.A: ApplyNow(); break;
            case ConsoleKey.D:
                if (runError != null) { engine.Discard(); Say("BACK TO THE VALUES THAT RUN"); pendingCheckedAt = DateTime.MinValue; }
                break;
            case ConsoleKey.Q: case ConsoleKey.Escape: quit = true; break;
        }
    }

    /// <summary>Backspace by key code or by character (consoles send 0x08 or 0x7F).</summary>
    private static bool IsBackspace(ConsoleKeyInfo k) =>
        k.Key == ConsoleKey.Backspace || k.KeyChar == '\b' || k.KeyChar == '\x7f';

    private void BeginEdit(Item item)
    {
        editBuffer = item.Get();
        editFresh = true;
        editPage = page;
        editIndex = selected[page];
    }

    /// <summary>Saves the typed value (Enter, Tab, or a click somewhere else).</summary>
    private void CommitEdit()
    {
        if (editBuffer == null) return;
        string text = editBuffer.Trim();
        editBuffer = null;
        var item = ItemsOf(editPage).ElementAtOrDefault(editIndex);
        if (item?.Set == null) return;
        if (text.Length == 0) { Say("EMPTY, KEPT THE OLD VALUE"); return; }
        if (!item.Set(text)) Say($"{text} NOT ACCEPTED FOR {item.Label.ToUpperInvariant()}");
        pendingCheckedAt = DateTime.MinValue;
    }

    private void DoUndo()
    {
        Say(engine.Undo() ? "UNDONE" : "NOTHING TO UNDO");
        pendingCheckedAt = DateTime.MinValue;
    }

    private void SetPage(Page p)
    {
        page = p;
        scroll = 0;
        editBuffer = null;
    }

    // ------------------------------------------------------------------ command bar

    private static readonly string[] Verbs =
    {
        "apply", "discard", "undo", "code", "paste", "profile", "new", "copy", "rename", "delete",
        "match", "hz", "dpi check", "chart", "curve", "profiles", "devices", "tools", "settings", "help", "quit",
    };

    /// <summary>Tab: completes the command, a profile name or a game name; lists choices when several fit.</summary>
    internal string Complete(string text)
    {
        string lower = text.ToLowerInvariant();
        IEnumerable<string> pool;
        string head;
        if (lower.StartsWith("profile ")) { head = text[..8]; pool = engine.ProfileNames; }
        else if (lower.StartsWith("game ")) { head = text[..5]; pool = Engine.Games.Select(g => g.Name); }
        else if (lower.StartsWith("match ") && !lower[6..].Any(char.IsDigit)) { head = text[..6]; pool = Engine.Games.Select(g => g.Name); }
        else
        {
            head = "";
            pool = Verbs.Concat(Enum.GetValues<Page>().SelectMany(ItemsOf).Where(Selectable).Select(i => i.Label.ToLowerInvariant())).Distinct();
        }
        string part = text[head.Length..];
        var found = pool.Where(o => o.StartsWith(part, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (found.Count == 0) { Say("NO MATCH"); return text; }
        if (found.Count == 1) return head + found[0] + " ";
        // Longest common prefix, and show the choices.
        string prefix = found[0];
        foreach (var f in found.Skip(1))
        {
            int n = 0;
            while (n < prefix.Length && n < f.Length && char.ToLowerInvariant(prefix[n]) == char.ToLowerInvariant(f[n])) n++;
            prefix = prefix[..n];
        }
        Say(string.Join(" · ", found.Take(10)) + (found.Count > 10 ? " …" : ""));
        return head + (prefix.Length > part.Length ? prefix : part);
    }

    /// <summary>
    /// Opens the test window in a second process ("rawaccel --hz"): its own focused
    /// window gets the full report rate, which this terminal never does.
    /// </summary>
    private void StartHzTest()
    {
        if (hzTest != null) { Say("THE HZ TEST IS ALREADY OPEN"); return; }
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "--hz")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            hzTest = System.Diagnostics.Process.Start(start);
            hzOutput = hzTest!.StandardOutput.ReadToEndAsync();
            Say("HZ TEST: CLICK THE TEST WINDOW, THEN MOVE THE MOUSE IN FAST CIRCLES");
        }
        catch (Exception ex)
        {
            hzTest = null;
            Say("COULD NOT START THE HZ TEST: " + ex.Message);
        }
    }

    private void FinishHzTest()
    {
        string output = "";
        try { output = hzOutput?.Result ?? ""; } catch (Exception) { }
        hzTest?.Dispose();
        hzTest = null;
        hzOutput = null;
        var rates = HzTest.ParseOutput(output);
        if (rates.Count == 0) { Say("HZ TEST: NO MOVEMENT MEASURED (CLICK THE WINDOW, THEN MOVE THE MOUSE)"); return; }
        foreach (var (id, hz) in rates) engine.TestedHz[id] = hz;
        var names = engine.BackEnd.Devices.Elements
            .Where(d => RawMouse.VidPid(d.HardwareID.ModelValue) is { } id && rates.ContainsKey(id))
            .Select(d => $"{d.Name.ModelValue}: {PollMeter.Label(rates[RawMouse.VidPid(d.HardwareID.ModelValue)!])}")
            .ToList();
        Say("POLLING RATE " + (names.Count > 0 ? string.Join(" · ", names) : string.Join(" · ", rates.Select(r => $"{r.Key}: {PollMeter.Label(r.Value)}")))
            + " · USE IT ON 2 DEVICES");
    }

    private void FinishDpiCheck()
    {
        long counts = Math.Abs(dpiCounts ?? 0);
        dpiCounts = null;
        double mult = engine.AppliedSlowMultiplier();
        if (counts < 50 || mult <= 0) { Say("NOT ENOUGH MOVEMENT. TRY AGAIN: MOVE 10 CM SLOWLY"); return; }
        double dpi = counts / (10 / 2.54) / mult;
        int rounded = (int)(Math.Round(dpi / 50) * 50);
        engine.CalcDpi = (int)Math.Round(dpi);
        Say($"MEASURED {dpi:0} DPI (NEAREST STEP {rounded}). SAVED AS THE CM/360 MOUSE DPI");
    }

    private void DrawDpiCheck(Screen s)
    {
        int w = Math.Min(s.Width - 8, 72), h = 14;
        int x = (s.Width - w) / 2, y = Math.Max(1, (s.Height - h) / 2);
        for (int j = 0; j < h; j++) s.Fill(x, y + j, w);
        s.Box(x, y, w, h, "DPI CHECK", Style.Bright);
        s.Text(x + 3, y + 2, "1  PUT THE MOUSE AT THE START OF A RULER", Style.Normal);
        s.Text(x + 3, y + 3, "2  MOVE IT EXACTLY 10 CM TO THE RIGHT, SLOWLY", Style.Normal);
        s.Text(x + 3, y + 4, "3  PRESS ENTER   ·   R RESTARTS   ·   ESC CANCELS", Style.Normal);
        long counts = Math.Abs(dpiCounts ?? 0);
        double mult = engine.AppliedSlowMultiplier();
        double dpi = mult > 0 ? counts / (10 / 2.54) / mult : 0;
        s.Text(x + 3, y + 7, "COUNTS", Style.Dim);
        s.Text(x + 16, y + 7, counts.ToString(CultureInfo.InvariantCulture), Style.Bright);
        s.Text(x + 3, y + 8, "READING", Style.Dim);
        s.Text(x + 16, y + 8, counts > 0 ? $"{dpi:0} DPI" : "—", Style.Bright);
        s.Text(x + 3, y + 10, $"CORRECTED FOR THE APPLIED SENSITIVITY (×{mult:0.###}).", Style.Dim, w - 6);
        s.Text(x + 3, y + 11, "MOVE SLOWLY SO ACCELERATION STAYS OFF.", Style.Dim, w - 6);
        hits.Clear();
    }

    /// <summary>
    /// ":" commands. Fixed words first (apply, undo, profile, new …); anything
    /// else is "LABEL VALUE" against the rows, e.g. "decay rate 0.2", "gain off".
    /// </summary>
    private void RunCommand(string text)
    {
        var parts = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        string verb = parts[0].ToLowerInvariant();
        string rest = string.Join(' ', parts.Skip(1));

        switch (verb)
        {
            case "help": case "?": help = true; return;
            case "q": case "quit": case "exit": quit = true; return;
            case "apply": ApplyNow(); return;
            case "discard": if (engine.Pending) { engine.Discard(); Say("BACK TO THE VALUES THAT RUN"); } else Say("NOTHING TO DISCARD"); return;
            case "undo": case "u": DoUndo(); return;
            case "code": case "share": case "export": Say(engine.CopyShareCode()); return;
            case "paste": case "import": Say(engine.PasteShareCode(rest.Length > 0 ? rest : null)); return;
            case "profile": case "p" when rest.Length > 0:
                if (rest.Length == 0) { Say("PROFILE NAME"); return; }
                Say(engine.SelectProfile(rest)); return;
            case "new": Say(engine.NewProfile(rest)); return;
            case "copy": case "dup": Say(engine.CopyProfile(rest)); return;
            case "rename": Say(rest.Length > 0 ? engine.RenameProfile(rest) : "RENAME NEW-NAME"); return;
            case "delete": Say(engine.DeleteProfile()); return;
            case "match": case "convert": Say(engine.Match(rest)); return;
            case "hz" when rest.Length == 0 || rest.Equals("test", StringComparison.OrdinalIgnoreCase):
            case "hztest": case "polling":
                StartHzTest(); return;
            case "dpicheck":
                engine.StartDpiCheck(); return;
            case "dpi" when rest.Equals("check", StringComparison.OrdinalIgnoreCase) || rest.Length == 0:
                engine.StartDpiCheck(); return;
            case "chart":
                chartMode = rest.ToLowerInvariant() switch
                {
                    var r when r.StartsWith("v") => ChartMode.Velocity,
                    var r when r.StartsWith("g") => ChartMode.Gain,
                    var r when r.StartsWith("s") => ChartMode.Sensitivity,
                    _ => (ChartMode)(((int)chartMode + 1) % 3),
                };
                return;
        }

        foreach (Page pg in Enum.GetValues<Page>())
            if (parts.Length == 1 && pg.ToString().StartsWith(verb, StringComparison.OrdinalIgnoreCase)) { SetPage(pg); return; }

        // "LABEL VALUE": longest label first, value is the rest.
        for (int n = parts.Length - 1; n >= 1; n--)
        {
            string label = string.Join(' ', parts.Take(n));
            string value = string.Join(' ', parts.Skip(n));
            if (FindItem(label) is { } found)
            {
                SetItem(found.Item, value);
                return;
            }
        }
        Say($"UNKNOWN: {text} · :HELP");
    }

    private (Item Item, Page Page)? FindItem(string label)
    {
        var order = new[] { page }.Concat(Enum.GetValues<Page>().Where(p => p != page));
        foreach (bool exact in new[] { true, false })
            foreach (var pg in order)
                foreach (var item in ItemsOf(pg))
                {
                    if (!Selectable(item)) continue;
                    bool hit = exact
                        ? string.Equals(item.Label, label, StringComparison.OrdinalIgnoreCase)
                        : item.Label.StartsWith(label, StringComparison.OrdinalIgnoreCase);
                    if (hit) return (item, pg);
                }
        return null;
    }

    private void SetItem(Item item, string value)
    {
        if (item.Set != null)
        {
            Say(item.Set(value) ? $"{item.Label} = {item.Get()}" : $"{item.Label}: {value} NOT ACCEPTED");
            return;
        }
        if (item.Step != null)
        {
            // Cycles (curve, gain, game …): step until the value matches.
            for (int i = 0; i < 40; i++)
            {
                if (item.Get().StartsWith(value, StringComparison.OrdinalIgnoreCase)) { Say($"{item.Label} = {item.Get()}"); return; }
                if (!item.Step(1)) break;
            }
            Say($"{item.Label}: NO OPTION {value}");
            return;
        }
        Say($"{item.Label} CAN'T BE SET");
    }

    private void AnswerSignIn(bool yes)
    {
        askSignIn = false;
        engine.SignInAsked = true;
        if (!yes) { Say("OK · TURN IT ON ANY TIME IN 5 SETTINGS"); return; }
        SignIn.Enabled = true;
        Say(SignIn.IsDevBuild()
            ? "STARTS WITH WINDOWS · THIS IS A TEST BUILD, INSTALL WITH SETUP SO IT KEEPS WORKING"
            : "STARTS WITH WINDOWS FROM NOW ON");
    }

    private void DrawSignInQuestion(Screen s)
    {
        int w = Math.Min(s.Width - 8, 76), h = 11;
        int x = (s.Width - w) / 2, y = Math.Max(1, (s.Height - h) / 2);
        for (int j = 0; j < h; j++) s.Fill(x, y + j, w);
        s.Box(x, y, w, h, "START WITH WINDOWS?", Style.Bright);
        s.Text(x + 3, y + 2, $"YOUR MOUSE IS RAW AGAIN AFTER A RESTART, UNTIL {Brand.Name.ToUpperInvariant()} STARTS.", Style.Normal, w - 6);
        s.Text(x + 3, y + 3, "START WITH WINDOWS OPENS IT IN THE TRAY WHEN YOU SIGN IN.", Style.Normal, w - 6);
        s.Text(x + 3, y + 4, "YOU CAN TURN IT OFF IN 5 SETTINGS.", Style.Dim, w - 6);
        s.Text(x + 3, y + h - 3, " Y TURN ON ", Style.Inverse);
        s.Text(x + 17, y + h - 3, " N NOT NOW ", Style.Dim);
        hits.Clear();
        Hit(x + 3, y + h - 3, 11, () => AnswerSignIn(true));
        Hit(x + 17, y + h - 3, 11, () => AnswerSignIn(false));
    }

    /// <returns>True when the screen needs a redraw.</returns>
    private bool Mouse(MouseInput m)
    {
        switch (m.Kind)
        {
            case MouseKind.Move:
                if (m.X == hoverX && m.Y == hoverY) return false;
                hoverX = m.X; hoverY = m.Y;
                int row = m.Y;
                bool changed = row != hoverRow;
                hoverRow = row;
                return changed || m.Y == TabRow;   // rows and tabs show hover
            case MouseKind.Wheel:
                if (askSignIn) return false;
                if (editBuffer == null) Move(Items(), -m.Wheel);
                return true;
            case MouseKind.Down:
                if (!m.Left || dpiCounts != null) return false;
                if (help) { help = false; return true; }
                Touched();
                if (editBuffer != null)
                {
                    if (m.Y == editRowY && m.X >= editX0 && m.X <= editX1) { editFresh = false; return true; }   // click in the field
                    engine.Checkpoint();
                    CommitEdit();   // click elsewhere saves what was typed
                }
                engine.Checkpoint();
                foreach (var h in hits)
                    if (m.Y == h.Y && m.X >= h.X && m.X < h.X + h.W)
                    {
                        h.Do();
                        return true;
                    }
                return true;
        }
        return false;
    }

    private void Change(Item? item, int dir)
    {
        if (item?.Step == null) return;
        if (!item.Step(dir)) Say("LIMIT REACHED");
        pendingCheckedAt = DateTime.MinValue;
    }

    // ------------------------------------------------------------------ render

    public void Render(Screen s)
    {
        s.Clear();
        hits.Clear();
        int W = s.Width, H = s.Height;
        if (W < 96 || H < 28)
        {
            string t = $"ENLARGE THE WINDOW ({W}×{H}, NEEDS 96×28)";
            s.Text(Math.Max(0, (W - t.Length) / 2), H / 2, t, Style.Bright);
            return;
        }

        // Logo, then what is running.
        for (int i = 0; i < Logo.Length; i++) s.Text(2, 1 + i, Logo[i], Style.Bright);
        var (state, style) = Status();
        s.Text(2, StatusRow, state, style);
        Hit(2, StatusRow, state.Length, () => { if (driver is Engine.DriverState.Stopped or Engine.DriverState.Other) Key(new ConsoleKeyInfo('a', ConsoleKey.A, false, false, false)); });
        s.Text(2 + state.Length + 3, StatusRow, $"{engine.Profile.Name.ModelValue.ToUpperInvariant()} · {engine.CurveType.ToUpperInvariant()}", Style.Normal);
        if (runError != null)
            s.Text(2, StatusRow + 1, (runError.ToUpperInvariant() + " · D GOES BACK"), Style.Red, W - 4);

        // Tabs.
        int tx = 2;
        foreach (Page pg in Enum.GetValues<Page>())
        {
            string label = $"{(int)pg + 1} {pg.ToString().ToUpperInvariant()}";
            bool on = pg == page;
            bool hover = !on && hoverY == TabRow && hoverX >= tx && hoverX < tx + label.Length + 2;
            s.Text(tx, TabRow, $" {label} ", on ? Style.Inverse : hover ? Style.Bright : Style.Dim);
            var target = pg;
            Hit(tx, TabRow, label.Length + 2, () => { page = target; scroll = 0; });
            tx += label.Length + 3;
        }

        // Left: rows. Right: the curve, or the input log on the Tools page.
        bool side = page is Page.Curve or Page.Profiles or Page.Tools;
        int listW = side ? Math.Min(64, W / 2 - 2) : Math.Min(96, W - 8);
        DrawItems(s, 2, ListRow, listW, H - 3 - ListRow);

        int rx = listW + 6, rw = W - rx - 2, boxH = H - 4;
        if (page == Page.Tools)
        {
            // No live rate here: Windows 11 caps background listeners (this view) at ~125 Hz.
            s.Box(rx, 1, rw, boxH, hzTest != null ? "INPUT  ·  HZ TEST RUNNING…" : "INPUT");
            DrawLog(s, rx + 2, 2, rw - 4, boxH - 2);
        }
        else if (side)
        {
            var (points, applied) = ChartCurves();
            s.Box(rx, 1, rw, boxH, chartMode.ToString().ToUpperInvariant() + "  ·  M SWITCHES" + (MouseIsRaw ? "  ·  RAW, DASHED = YOUR CURVE" : applied != null ? "  ·  DASHED = RUNNING" : ""));
            Hit(rx + 2, 1, rw - 4, () => chartMode = (ChartMode)(((int)chartMode + 1) % 3));
            Chart.Draw(s, rx + 2, 3, rw - 5, boxH - 4, points, applied, chartMode, liveSpeed);
        }

        // Footer.
        if (command != null)
        {
            s.Fill(2, H - 2, listW + 6, ' ', Style.Inverse);
            s.Text(3, H - 2, ":" + command + "_", Style.Inverse, listW + 4);
            if (command.Length == 0) s.Text(5, H - 2, " TYPE A COMMAND · HELP · ESC CLOSES", Style.Inverse, listW);
        }
        else if (DateTime.Now < messageUntil) s.Text(2, H - 2, "> " + message, Style.Bright, W - 4);
        else if (editBuffer != null) s.Text(2, H - 2, "TYPE A VALUE · ENTER OR CLICK AWAY SAVES · DEL CLEARS · ESC CANCELS", Style.Bright, W - 8);
        else s.Text(2, H - 2, "↑↓ MOVE  ←→ CHANGE  TYPE A NUMBER  TAB PAGE  U UNDO  ? HELP", Style.Faint);

        if (update != null && command == null)
        {
            string ready = $" UPDATE {update.Version} READY · ! INSTALLS ";
            s.Text(W - ready.Length - 2, H - 2, ready, Style.Inverse);
            Hit(W - ready.Length - 2, H - 2, ready.Length, InstallUpdate);
        }
        if (help) DrawHelp(s);
        if (dpiCounts != null) DrawDpiCheck(s);
        if (askSignIn) DrawSignInQuestion(s);
    }

    /// <summary>Nothing is applied to the mouse: something stopped it.</summary>
    private bool MouseIsRaw => started && applying == null && driver == Engine.DriverState.Stopped;

    /// <summary>
    /// The line the live dot sits on is what the mouse really does: the curve while it
    /// runs, a flat 1 while the mouse is raw (your curve is dashed then).
    /// </summary>
    internal ((double X, double Y)[] Main, (double X, double Y)[]? Dashed) ChartCurves()
    {
        var curve = engine.Points();
        return MouseIsRaw ? (curve.Select(p => (p.X, 1.0)).ToArray(), curve) : (curve, engine.AppliedPointsIfDifferent());
    }

    /// <summary>What the mouse is running right now.</summary>
    private (string Text, Style Style) Status()
    {
        char spin = Spinner[(int)(Environment.TickCount64 / 80 % Spinner.Length)];
        if (!started)
            return applying != null ? ($"{spin} STARTING", Style.Bright) : runError != null ? ("● NOT RUNNING", Style.Red) : ("● STARTING", Style.Dim);
        if (applying == null && driver == Engine.DriverState.Stopped) return ("● OFF · A STARTS IT", Style.Red);
        if (applying == null && driver == Engine.DriverState.Other) return ("● ANOTHER APP TOOK OVER · A TAKES IT BACK", Style.Yellow);
        if (runError != null) return ("● RUNNING THE OLD VALUES", Style.Red);
        if (!engine.InUse) return ("● NO MOUSE USES THIS PROFILE", Style.Red);
        return (applying != null ? $"{spin} RUNNING" : "● RUNNING", Style.Green);
    }

    private void DrawItems(Screen s, int x, int y, int w, int h)
    {
        var items = Items();
        if (!Selectable(items.ElementAtOrDefault(selected[page]) ?? Item.Section(""))) Move(items, 1);
        int sel = selected[page];

        // Row positions (sections get a blank line above them).
        var rows = new List<(Item item, int index, int row)>();
        int r = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Header && i > 0) r++;
            rows.Add((items[i], i, r));
            r++;
        }
        int selRow = rows.FirstOrDefault(t => t.index == sel).row;
        if (selRow < scroll) scroll = Math.Max(0, selRow - 1);
        if (selRow >= scroll + h) scroll = selRow - h + 1;

        const int valueW = 20;
        const int wasW = 12;   // room for "WAS 1.25" after the value
        int labelW = w - valueW - 4 - wasW;
        foreach (var (item, index, row) in rows)
        {
            int yy = y + row - scroll;
            if (yy < y || yy >= y + h) continue;

            if (item.Header)
            {
                s.Text(x, yy, item.Label.ToUpperInvariant(), Style.Bright);
                continue;
            }

            bool isSel = index == sel;
            string label = item.Label.ToUpperInvariant();
            int lx = x + 2;
            bool hover = !isSel && Selectable(item) && hoverY == yy && hoverX >= lx && hoverX < x + w;
            s.Text(lx, yy, label, isSel ? Style.Inverse : hover ? Style.Bright : (Selectable(item) ? Style.Normal : Style.Dim), labelW);
            if (Selectable(item))
            {
                int captured = index;
                var it = item;
                // Label: select (and run an action row). Arrows: step. Value: type it.
                Hit(lx, yy, labelW, () =>
                {
                    selected[page] = captured;
                    if (it.Activate != null && it.Step == null) { it.Activate(); pendingCheckedAt = DateTime.MinValue; }
                });
            }
            int dotsFrom = lx + Math.Min(label.Length, labelW) + 1;
            for (int d = dotsFrom; d < lx + labelW; d++) s.Put(d, yy, '.', Style.Faint);

            int vx = lx + labelW + 1;
            if (Selectable(item))
            {
                int captured = index;
                var it = item;
                if (it.Activate != null && it.Step == null)
                    Hit(vx, yy, valueW + 2, () => { selected[page] = captured; it.Activate(); pendingCheckedAt = DateTime.MinValue; });
                else
                {
                    if (it.Step != null)
                    {
                        Hit(vx, yy, 2, () => { selected[page] = captured; Change(it, -1); });
                        Hit(vx + valueW - 1, yy, 2, () => { selected[page] = captured; Change(it, 1); });
                    }
                    Hit(vx + 2, yy, valueW - 3, () =>
                    {
                        selected[page] = captured;
                        if (it.Set != null) BeginEdit(it);
                        else if (it.Step != null) Change(it, 1);   // e.g. On/Off: click flips it
                    });
                }
            }
            if (isSel && editBuffer != null && editPage == page)
            {
                s.Text(vx, yy, "[", Style.Bright);
                if (editFresh) s.Text(vx + 2, yy, editBuffer, Style.Inverse, valueW - 3);
                else s.Text(vx + 2, yy, editBuffer + "_", Style.Bright, valueW - 3);
                s.Text(vx + valueW, yy, "]", Style.Bright);
                editRowY = yy; editX0 = vx; editX1 = vx + valueW;
            }
            else if (item.Activate != null && item.Step == null)
            {
                string v = item.Get();
                string text = string.IsNullOrEmpty(v) ? "[ ENTER ]" : $"[ {v.ToUpperInvariant()} ]";
                s.Text(vx, yy, text, item.Danger ? Style.Red : (isSel ? Style.Bright : Style.Dim), valueW + 2);
            }
            else
            {
                string v = (item.Get() + (item.Unit.Length > 0 ? " " + item.Unit : "")).ToUpperInvariant();
                bool arrows = item.Step != null;
                // Stepped values fit between the arrows; plain values use the row's full width.
                int fit = arrows ? valueW - 4 : Math.Max(valueW, x + w + 3 - vx);
                string inner = v.Length > fit ? v[..(fit - 1)] + "…" : v;
                string text = arrows ? $"< {inner.PadLeft((valueW - 4 + inner.Length) / 2).PadRight(valueW - 4)} >" : inner;
                s.Text(vx, yy, text, isSel ? Style.Bright : Style.Normal, Math.Max(valueW + 2, w - labelW));
                if (item.IsChanged)
                {
                    // Fits before the chart box, or shrinks to a marker.
                    int room = x + w + 3 - (vx + valueW + 2);
                    string was = $"WAS {item.Applied()!.ToUpperInvariant()}";
                    s.Text(vx + valueW + 2, yy, was.Length <= room ? was : "*", was.Length <= room ? Style.Dim : Style.Bright);
                }
            }
        }

        if (scroll > 0) s.Text(x + w - 2, y, "↑", Style.Dim);
        if (rows.Count > 0 && rows[^1].row - scroll >= h) s.Text(x + w - 2, y + h - 1, "↓", Style.Dim);
    }

    private void DrawLog(Screen s, int x, int y, int w, int h)
    {
        // Text on the left, a small XY pad on the right with the last movement.
        int padW = Math.Min(24, w / 3), textW = w - padW - 2;
        int row = 0;
        foreach (var m in log)
        {
            if (row >= h) break;
            string line = $"{m.At:HH:mm:ss.fff}  X {m.Dx,5}  Y {m.Dy,5}  {m.Speed,7:0.0} C/MS";
            s.Text(x, y + row, line, row == 0 ? Style.Bright : Style.Dim, textW);
            row++;
        }
        if (log.Count == 0) s.Text(x, y, mouse.Available ? "MOVE THE MOUSE…" : "RAW INPUT UNAVAILABLE", Style.Dim);

        int px = x + w - padW;
        for (int j = 0; j < h; j++)
            for (int i = 0; i < padW; i++)
                s.Put(px + i, y + j, (i % 4 == 0 && j % 2 == 0) ? '·' : ' ', Style.Faint);
        if (log.First is { } last)
        {
            double scale = 40.0;
            int cx = px + padW / 2 + (int)Math.Clamp(last.Value.Dx / scale * padW / 2, -padW / 2, padW / 2 - 1);
            int cy = y + h / 2 + (int)Math.Clamp(last.Value.Dy / scale * h / 2, -h / 2, h / 2 - 1);
            s.Put(cx, cy, '●', Style.Red);
        }
    }

    // ------------------------------------------------------------------ logo

    private void DrawHelp(Screen s)
    {
        (string Key, string What)[] keys =
        {
            ("↑ ↓", "MOVE"), ("← →", "CHANGE A VALUE"), ("0-9", "TYPE A VALUE · ENTER SAVES · ESC CANCELS"), ("TAB", "NEXT PAGE"),
            ("U", "UNDO"), ("A", "START AGAIN"), ("M", "SENSITIVITY / VELOCITY / GAIN CHART"),
            ("C  V", "COPY / PASTE A SHARE CODE"), ("Q", "CLOSE THE WINDOW, KEEPS RUNNING IN THE TRAY"), ("", ""),
            (":sens 1.2", "SET ANY ROW BY ITS NAME"), (":curve natural", "PICK A CURVE"), (":profile NAME", "SWITCH PROFILE"),
            (":new :copy :rename NAME", "PROFILES · :delete"), (":match cs2 1.1", "CONVERT A SENSITIVITY"),
            (":hz", "TEST THE REAL POLLING RATE"), (":dpi check", "MEASURE THE REAL DPI"), ("", ""),
            ("TRAY ICON", "GREEN ON · RED OFF · RIGHT CLICK FOR MORE"),
        };
        int w = Math.Min(s.Width - 8, 84), h = Math.Min(keys.Length + 5, s.Height - 2);
        int x = (s.Width - w) / 2, y = Math.Max(1, (s.Height - h) / 2);
        for (int j = 0; j < h; j++) s.Fill(x, y + j, w);
        s.Box(x, y, w, h, "HELP", Style.Bright);
        for (int i = 0; i < keys.Length && i < h - 4; i++)
        {
            s.Text(x + 3, y + 2 + i, keys[i].Key.StartsWith(':') ? keys[i].Key : keys[i].Key.ToUpperInvariant(), Style.Bright, 25);
            s.Text(x + 29, y + 2 + i, keys[i].What, Style.Normal, w - 32);
        }
        s.Text(x + 3, y + h - 2, "ANY KEY CLOSES", Style.Dim);
        hits.Clear();
    }

    /// <summary>Our own 5-row block letters, so a new name only needs Brand.Name.</summary>
    private static string[] BuildLogo(string text)
    {
        const string Letters =
            "A:.###.|#...#|#####|#...#|#...# B:####.|#...#|####.|#...#|####. C:.####|#....|#....|#....|.#### D:####.|#...#|#...#|#...#|####. " +
            "E:#####|#....|####.|#....|##### F:#####|#....|####.|#....|#.... G:.####|#....|#..##|#...#|.#### H:#...#|#...#|#####|#...#|#...# " +
            "I:###|.#.|.#.|.#.|### J:..###|...#.|...#.|#..#.|.##.. K:#...#|#..#.|###..|#..#.|#...# L:#....|#....|#....|#....|##### " +
            "M:#...#|##.##|#.#.#|#...#|#...# N:#...#|##..#|#.#.#|#..##|#...# O:.###.|#...#|#...#|#...#|.###. P:####.|#...#|####.|#....|#.... " +
            "Q:.###.|#...#|#.#.#|#..#.|.##.# R:####.|#...#|####.|#..#.|#...# S:.####|#....|.###.|....#|####. T:#####|..#..|..#..|..#..|..#.. " +
            "U:#...#|#...#|#...#|#...#|.###. V:#...#|#...#|#...#|.#.#.|..#.. W:#...#|#...#|#.#.#|##.##|#...# X:#...#|.#.#.|..#..|.#.#.|#...# " +
            "Y:#...#|.#.#.|..#..|..#..|..#.. Z:#####|...#.|..#..|.#...|#####";
        var font = Letters.Split(' ').ToDictionary(l => l[0], l => l[2..].Split('|'));
        var rows = new string[5];
        for (int r = 0; r < 5; r++)
            rows[r] = string.Join(" ", text.Select(c => (font.TryGetValue(c, out var g) ? g[r] : "..").Replace('#', '█').Replace('.', ' ')));
        return rows;
    }

    // ------------------------------------------------------------------ test hook

    /// <summary>Types keys / ":" commands as if from the keyboard (for --render tests).</summary>
    public void Script(string script)
    {
        static ConsoleKeyInfo K(char c) => new(c, c switch
        {
            '\r' => ConsoleKey.Enter,
            >= 'a' and <= 'z' => (ConsoleKey)char.ToUpperInvariant(c),
            >= 'A' and <= 'Z' => (ConsoleKey)c,
            >= '0' and <= '9' => (ConsoleKey)c,
            ' ' => ConsoleKey.Spacebar,
            _ => ConsoleKey.Oem1,
        }, false, false, false);

        foreach (var step in script.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (step.Length == 1) { Key(K(step[0])); continue; }
            if (step.StartsWith("@>"))
            {
                // "@>LABEL": left-click the value of the row whose label starts with LABEL.
                pendingCache = engine.Pending;
                var screen = new Screen(160, 50, plain: true);
                Render(screen);
                var lines = screen.Snapshot().Split('\n');
                int row = Array.FindIndex(lines, l => l.Length > 72 && l[..72].TrimStart().StartsWith(step[2..] + " .", StringComparison.Ordinal));
                if (row < 0) { Say($"SCRIPT: ROW {step[2..]} NOT ON SCREEN"); continue; }
                int open = lines[row].IndexOfAny(new[] { '<', '[' });
                Mouse(new MouseInput(MouseKind.Down, open + 4, row, true, false, 0, false));
                continue;
            }
            if (step[0] == '@')
            {
                // "@TEXT": left-click the first place TEXT is drawn (as a real click would land).
                pendingCache = engine.Pending;
                var screen = new Screen(160, 50, plain: true);
                Render(screen);
                var lines = screen.Snapshot().Split('\n');
                int row = Array.FindIndex(lines, l => l.Contains(step[1..], StringComparison.Ordinal));
                if (row < 0) { Say($"SCRIPT: {step[1..]} NOT ON SCREEN"); continue; }
                int col = lines[row].IndexOf(step[1..], StringComparison.Ordinal);
                Mouse(new MouseInput(MouseKind.Down, col, row, true, false, 0, false));
                continue;
            }
            if (step[0] == '!')
            {
                // "!KEY": a named key, e.g. !Backspace, !Delete, !Enter, !Escape.
                var key = Enum.Parse<ConsoleKey>(step[1..], true);
                char ch = key switch { ConsoleKey.Backspace => '\b', ConsoleKey.Enter => '\r', ConsoleKey.Escape => '\x1b', _ => '\0' };
                Key(new ConsoleKeyInfo(ch, key, false, false, false));
                continue;
            }
            if (step[0] == '~')
            {
                // "~TEXT": types TEXT key by key (no command bar).
                foreach (char c in step[1..]) Key(K(c));
                continue;
            }
            Key(K(':'));
            foreach (char c in step) Key(K(c));
            Key(K('\r'));
        }
    }

    internal void CheckDriverNow() { driver = engine.Compare(engine.ReadDriver()); }

    public void GoTo(string pageName) => page = Enum.TryParse<Page>(pageName, true, out var pg) ? pg : Page.Curve;

    /// <summary>Renders one page into plain text (for --render snapshots, no console).</summary>
    public string Snapshot(string pageName, int w, int h)
    {
        pendingCache = engine.Pending;
        var s = new Screen(w, h, plain: true);
        Render(s);
        // RAWACCEL_RENDER_STYLES=1: the text, a line "---", then one style digit per cell
        // (docs/tools/screenshot.py turns that into the README pictures).
        return Environment.GetEnvironmentVariable("RAWACCEL_RENDER_STYLES") == "1"
            ? s.Snapshot() + "---\n" + s.StyleMap()
            : s.Snapshot();
    }
}
