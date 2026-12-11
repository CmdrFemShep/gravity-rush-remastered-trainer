using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed class TrainerForm : Form
{
    private readonly TrainerEngine engine = new TrainerEngine();
    private readonly SpecialMoveInput specialInput;
    private readonly BattleshipFreeze battleshipFreeze;
    private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    private readonly System.Windows.Forms.Timer hotkeyTimer = new System.Windows.Forms.Timer();
    private readonly int trainerPid = System.Diagnostics.Process.GetCurrentProcess().Id;
    private readonly Color surface = Color.FromArgb(35, 42, 50);
    private readonly Color ink = Color.FromArgb(235, 240, 244);
    private readonly Color muted = Color.FromArgb(166, 181, 191);
    private readonly Color accent = Color.FromArgb(83, 219, 211);
    private Label statusText;
    private Label errorText;
    private Label gemCount;
    private Label hotkeyText;
    private CheckBox health;
    private CheckBox gravity;
    private CheckBox damage;
    private Button powerUnlock;
    private CheckBox microShortcut;
    private CheckBox battleship;
    private NumericUpDown gems;
    private Button attach;
    private Button setGems;
    private Button readGems;
    private Button disableAll;
    private bool syncing;
    private bool closing;
    private bool disposed;
    private bool allowClose;
    private Task macroTask;
    private Task battleshipTask;
    private bool battleshipBusy;
    private bool battleshipTarget;
    private int heldKeys;
    private readonly bool startBattleship;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    public TrainerForm(bool startBattleship = false)
    {
        this.startBattleship = startBattleship;
        specialInput = new SpecialMoveInput(engine);
        battleshipFreeze = new BattleshipFreeze(engine);
        Text = "Gravity Rush Trainer v5";
        ClientSize = new Size(620, 890);
        MinimumSize = new Size(636, 929);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(22, 28, 35);
        ForeColor = ink;
        Font = new Font("Segoe UI", 10F);
        AutoScaleMode = AutoScaleMode.Dpi;
        MaximizeBox = false;

        var layout = new TableLayoutPanel();
        layout.Dock = DockStyle.Fill;
        layout.Padding = new Padding(24, 18, 24, 14);
        layout.ColumnCount = 1;
        layout.RowCount = 13;
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 70F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 80F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 66F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 66F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 66F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 66F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 66F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 66F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 108F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 49F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46F));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        Controls.Add(layout);

        var heading = new Panel();
        heading.Dock = DockStyle.Fill;
        var title = MakeLabel("GRAVITY RUSH", 20F, FontStyle.Bold, ink);
        title.SetBounds(0, 0, 540, 35);
        var subtitle = MakeLabel("Remastered  /  trainer v5", 10F, FontStyle.Regular, muted);
        subtitle.SetBounds(1, 39, 540, 23);
        heading.Controls.Add(title);
        heading.Controls.Add(subtitle);
        layout.Controls.Add(heading, 0, 0);

        var connection = MakeCard();
        statusText = MakeLabel("Waiting for the game", 10F, FontStyle.Regular, ink);
        statusText.SetBounds(14, 11, 390, 46);
        statusText.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
        attach = MakeButton("Attach", true);
        attach.SetBounds(432, 15, 112, 34);
        attach.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        attach.Click += delegate { Run(AttachGame); };
        connection.Controls.Add(statusText);
        connection.Controls.Add(attach);
        layout.Controls.Add(connection, 0, 1);

        health = AddToggle(layout, 2, "Infinite health", "Keep Kat's health from decreasing", "F1", delegate(bool enabled) { engine.SetHealth(enabled); });
        gravity = AddToggle(layout, 3, "Infinite gravity time", "Keep gravity energy from draining", "F2", delegate(bool enabled) { engine.SetGravity(enabled); });
        damage = AddToggle(layout, 4, "High damage", "Boss stages and finishers still require normal actions", "F3", delegate(bool enabled) { engine.SetDamage(enabled); });
        var powerCard = MakeCard();
        powerUnlock = MakeButton("Unlock gravity powers", true);
        powerUnlock.SetBounds(14, 7, 300, 29);
        powerUnlock.Click += delegate { UnlockPowers(); };
        var powerDescription = MakeLabel("Press again if a checkpoint disables gravity", 9F, FontStyle.Regular, muted);
        powerDescription.SetBounds(14, 38, 475, 20);
        var powerKey = MakeLabel("F5", 10F, FontStyle.Bold, accent);
        powerKey.SetBounds(492, 12, 52, 24);
        powerKey.TextAlign = ContentAlignment.MiddleRight;
        powerKey.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        powerCard.Controls.AddRange(new Control[] { powerUnlock, powerDescription, powerKey });
        layout.Controls.Add(powerCard, 0, 5);
        microShortcut = AddToggle(layout, 6, "Enable F6 Micro Black Hole", "Press F6 in gameplay; normal cooldown still applies", "F6", delegate(bool enabled) { if (!enabled) specialInput.Cancel(); });
        battleship = AddToggle(layout, 7, "Freeze battleship fire damage", "Ship durability stops draining; extinguished fires stay out", "F7", delegate(bool enabled) { SetBattleshipFreeze(enabled); });

        var gemCard = MakeCard();
        var gemTitle = MakeLabel("Precious gems", 11F, FontStyle.Bold, ink);
        gemTitle.SetBounds(14, 9, 250, 25);
        gemCount = MakeLabel("Current: --", 9.5F, FontStyle.Regular, muted);
        gemCount.SetBounds(14, 37, 185, 25);
        gems = new NumericUpDown();
        gems.SetBounds(14, 66, 184, 27);
        gems.Minimum = 0;
        gems.Maximum = 9999999;
        gems.ThousandsSeparator = true;
        gems.BackColor = Color.FromArgb(18, 25, 32);
        gems.ForeColor = ink;
        gems.BorderStyle = BorderStyle.FixedSingle;
        setGems = MakeButton("Set gems", true);
        setGems.SetBounds(210, 62, 134, 32);
        setGems.Click += delegate { Run(delegate { engine.SetGems(Decimal.ToInt32(gems.Value)); }); };
        readGems = MakeButton("Read current", false);
        readGems.SetBounds(356, 62, 188, 32);
        readGems.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        readGems.Click += delegate { Run(delegate { engine.RefreshStatus(); if (engine.GemCount.HasValue) gems.Value = Math.Max(gems.Minimum, Math.Min(gems.Maximum, engine.GemCount.Value)); }); };
        gemCard.Controls.AddRange(new Control[] { gemTitle, gemCount, gems, setGems, readGems });
        layout.Controls.Add(gemCard, 0, 8);

        disableAll = MakeButton("Disable toggle cheats   F4", false);
        disableAll.Dock = DockStyle.Fill;
        disableAll.Margin = new Padding(0, 7, 0, 3);
        disableAll.Click += delegate { Run(DisableEverything); };
        layout.Controls.Add(disableAll, 0, 9);

        hotkeyText = MakeLabel("F1 health / F2 time / F3 damage / F4 off / F5 powers / F6 move / F7 ship", 9F, FontStyle.Regular, muted);
        hotkeyText.Dock = DockStyle.Fill;
        hotkeyText.TextAlign = ContentAlignment.MiddleLeft;
        layout.Controls.Add(hotkeyText, 0, 10);

        var note = MakeLabel("Toggles start off and restore on exit. Gem changes can be saved by the game. Bosses may still require scripted phases.", 9F, FontStyle.Regular, muted);
        note.Dock = DockStyle.Fill;
        layout.Controls.Add(note, 0, 11);
        errorText = MakeLabel("", 9F, FontStyle.Regular, Color.FromArgb(255, 180, 150));
        errorText.Dock = DockStyle.Fill;
        layout.Controls.Add(errorText, 0, 12);

        timer.Interval = 750;
        timer.Tick += delegate
        {
            if (closing || BattleshipBusy) return;
            try { engine.RefreshStatus(); battleshipFreeze.Refresh(); Sync(); }
            catch (Exception ex) { ShowError(ex); Sync(); }
        };
        hotkeyTimer.Interval = 50;
        hotkeyTimer.Tick += delegate { PollHotkeys(); };
        syncing = true;
        microShortcut.Checked = true;
        syncing = false;
        Sync();
    }

    private Label MakeLabel(string text, float size, FontStyle style, Color color)
    {
        return new Label { Text = text, ForeColor = color, Font = new Font("Segoe UI", size, style), BackColor = Color.Transparent };
    }

    private Panel MakeCard()
    {
        return new Panel { Size = new Size(572, 74), Dock = DockStyle.Fill, BackColor = surface, Margin = new Padding(0, 0, 0, 6) };
    }

    private Button MakeButton(string text, bool primary)
    {
        var button = new Button();
        button.Text = text;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Color.FromArgb(85, 105, 116);
        button.BackColor = primary ? accent : surface;
        button.ForeColor = primary ? Color.FromArgb(15, 37, 42) : ink;
        button.Cursor = Cursors.Hand;
        button.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
        button.UseVisualStyleBackColor = false;
        return button;
    }

    private CheckBox AddToggle(TableLayoutPanel layout, int row, string title, string detail, string key, Action<bool> change)
    {
        var card = MakeCard();
        var box = new CheckBox();
        box.Text = title;
        box.AutoSize = false;
        box.SetBounds(14, 6, 405, 26);
        box.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
        box.ForeColor = ink;
        box.Cursor = Cursors.Hand;
        box.CheckedChanged += delegate { if (!syncing) Run(delegate { change(box.Checked); }); };
        var description = MakeLabel(detail, 9F, FontStyle.Regular, muted);
        description.SetBounds(33, 34, 455, 22);
        var hotkey = MakeLabel(key, 10F, FontStyle.Bold, accent);
        hotkey.SetBounds(492, 16, 52, 24);
        hotkey.TextAlign = ContentAlignment.MiddleRight;
        hotkey.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        card.Controls.AddRange(new Control[] { box, description, hotkey });
        layout.Controls.Add(card, 0, row);
        return box;
    }

    private void Run(Action action)
    {
        if (closing || BattleshipBusy) return;
        errorText.Text = "";
        try { action(); }
        catch (Exception ex) { ShowError(ex); }
        finally { Sync(); }
    }

    private void ShowError(Exception ex)
    {
        errorText.ForeColor = Color.FromArgb(255, 180, 150);
        errorText.Text = ex.Message;
    }

    private void UnlockPowers()
    {
        Run(delegate
        {
            engine.UnlockGravityPowers();
            errorText.ForeColor = accent;
            errorText.Text = "Gravity powers unlocked. Press F5 again if a checkpoint disables them.";
        });
    }

    private void AttachGame()
    {
        engine.Attach();
        specialInput.Recover();
        battleshipFreeze.Recover();
    }

    private void DisableEverything()
    {
        specialInput.Cancel();
        try { battleshipFreeze.SetEnabled(false); }
        finally { engine.DisableAll(); }
    }

    private bool BattleshipBusy
    {
        get { return battleshipBusy; }
    }

    private async void SetBattleshipFreeze(bool enabled)
    {
        if (closing || BattleshipBusy || (macroTask != null && !macroTask.IsCompleted)) return;
        battleshipBusy = true;
        battleshipTarget = enabled;
        errorText.ForeColor = accent;
        errorText.Text = enabled ? "Finding the battleship mission... This can take up to a minute." : "Restoring battleship settings...";
        try
        {
            // Scanning the guest heap must not block the Windows message loop.
            // Other engine actions stay disabled until this operation completes.
            battleshipTask = Task.Run(delegate { battleshipFreeze.SetEnabled(enabled); });
            Sync();
            await battleshipTask;
            if (!closing) errorText.Text = battleshipFreeze.Status;
        }
        catch (Exception ex) { if (!closing) ShowError(ex); }
        finally
        {
            battleshipTask = null;
            battleshipBusy = false;
            if (!closing) Sync();
        }
    }

    private bool GameIsForeground()
    {
        uint foregroundPid;
        GetWindowThreadProcessId(GetForegroundWindow(), out foregroundPid);
        return engine.IsAttached && foregroundPid == (uint)engine.ProcessId;
    }

    private async void TriggerMicro()
    {
        if (closing || BattleshipBusy || !microShortcut.Checked || (macroTask != null && !macroTask.IsCompleted) || !GameIsForeground()) return;
        errorText.ForeColor = accent;
        errorText.Text = "Sending Micro Black Hole input...";
        try
        {
            macroTask = specialInput.TriggerMicroAsync(GameIsForeground);
            Sync();
            await macroTask;
            if (!closing) errorText.Text = "Micro Black Hole input sent. The move must be unlocked and ready.";
        }
        catch (OperationCanceledException)
        {
            if (!closing) errorText.Text = "Special-move shortcut canceled.";
        }
        catch (Exception ex) { if (!closing) ShowError(ex); }
        finally
        {
            macroTask = null;
            if (!closing) Sync();
        }
    }

    private void Sync()
    {
        syncing = true;
        try
        {
            bool attached = engine.IsAttached;
            bool available = attached && !closing && !BattleshipBusy;
            statusText.Text = engine.Status;
            health.Checked = engine.HealthEnabled;
            gravity.Checked = engine.GravityEnabled;
            damage.Checked = engine.DamageEnabled;
            battleship.Checked = BattleshipBusy ? battleshipTarget : battleshipFreeze.Enabled;
            health.Enabled = gravity.Enabled = damage.Enabled = powerUnlock.Enabled = available;
            microShortcut.Enabled = available;
            battleship.Enabled = available && (macroTask == null || macroTask.IsCompleted);
            gems.Enabled = setGems.Enabled = readGems.Enabled = available;
            disableAll.Enabled = available;
            attach.Text = attached ? "Reattach" : "Attach";
            attach.Enabled = !closing && !BattleshipBusy && (macroTask == null || macroTask.IsCompleted);
            gemCount.Text = engine.GemCount.HasValue ? "Current: " + engine.GemCount.Value.ToString("N0") : "Current: --";
        }
        finally { syncing = false; }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Run(AttachGame);
        timer.Start();
        hotkeyTimer.Start();
        if (startBattleship && engine.IsAttached) SetBattleshipFreeze(true);
    }

    private void PollHotkeys()
    {
        int pressed = 0;
        for (int i = 0; i < 7; i++) if ((GetAsyncKeyState((int)Keys.F1 + i) & 0x8000) != 0) pressed |= 1 << i;
        int edges = pressed & ~heldKeys;
        heldKeys = pressed;
        uint foregroundPid;
        GetWindowThreadProcessId(GetForegroundWindow(), out foregroundPid);
        if (closing || BattleshipBusy || !engine.IsAttached || (foregroundPid != (uint)trainerPid && foregroundPid != (uint)engine.ProcessId)) return;
        if ((edges & 1) != 0) Run(delegate { engine.SetHealth(!engine.HealthEnabled); });
        if ((edges & 2) != 0) Run(delegate { engine.SetGravity(!engine.GravityEnabled); });
        if ((edges & 4) != 0) Run(delegate { engine.SetDamage(!engine.DamageEnabled); });
        if ((edges & 16) != 0) UnlockPowers();
        if ((edges & 32) != 0 && (edges & 8) == 0 && GameIsForeground()) TriggerMicro();
        if ((edges & 8) != 0) Run(DisableEverything);
        if ((edges & 64) != 0 && (edges & 8) == 0) SetBattleshipFreeze(!battleshipFreeze.Enabled);
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        if (allowClose) { base.OnFormClosing(e); return; }
        e.Cancel = true;
        base.OnFormClosing(e);
        if (closing) return;
        closing = true;
        timer.Stop();
        hotkeyTimer.Stop();
        Sync();
        try
        {
            specialInput.Cancel();
            Task pending = macroTask;
            if (pending != null)
            {
                // Awaiting keeps the UI responsive while the helper's finally
                // restores input. Dispose below retries any retained journal.
                try { await pending; } catch { }
            }
            Task pendingBattleship = battleshipTask;
            if (pendingBattleship != null)
            {
                // Keep the engine handle alive until discovery and any owned
                // writes complete, then restore them before disposing it.
                try { await pendingBattleship; } catch { }
            }
            specialInput.Dispose();
            battleshipFreeze.Dispose();
            engine.Dispose();
            disposed = true;
            allowClose = true;
            Close();
        }
        catch (Exception ex)
        {
            closing = false;
            errorText.ForeColor = Color.FromArgb(255, 180, 150);
            errorText.Text = "Restore failed: " + ex.Message + " Close the game, then close the trainer.";
            timer.Start();
            hotkeyTimer.Start();
            Sync();
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        timer.Dispose();
        hotkeyTimer.Dispose();
        if (!disposed) { specialInput.Dispose(); battleshipFreeze.Dispose(); engine.Dispose(); }
        base.OnFormClosed(e);
    }
}

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        bool created;
        using (var single = new Mutex(false, "Local\\Codex.GravityRushTrainer.CUSA01113", out created))
        {
            if (!created)
            {
                MessageBox.Show("A Gravity Rush trainer is already running. Close it normally before opening v5.", "Gravity Rush Trainer v5", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrainerForm(Array.IndexOf(args, "--battleship") >= 0));
        }
    }
}
