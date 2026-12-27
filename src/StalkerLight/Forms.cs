namespace StalkerLight;

/// <summary>Shared window: rows of settings, a progress bar, and one job at a time.</summary>
public abstract class JobForm : Form
{
    protected readonly TableLayoutPanel Rows = new() { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(16), AutoSize = true };
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Fill, Maximum = 1000, Height = 22 };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(620, 0), Margin = new Padding(3, 8, 3, 8) };
    private readonly Button _cancel = new() { Text = "Stop", AutoSize = true, Enabled = false };
    private readonly List<Control> _inputs = [];
    private CancellationTokenSource? _running;

    protected JobForm(string title)
    {
        Text = title;
        Font = new Font("Segoe UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(680, 480);
        MinimumSize = new Size(600, 380);
        StartPosition = FormStartPosition.CenterScreen;
        Rows.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        Rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Rows.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        Controls.Add(Rows);
        _cancel.Click += (_, _) => { _cancel.Enabled = false; _running?.Cancel(); };
        FormClosing += (_, e) =>
        {
            if (_running == null) return;
            e.Cancel = true;
            Say("Press Stop first, then close the window.");
        };
    }

    private Label Caption(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 12, 8) };
    protected T Input<T>(T control) where T : Control { _inputs.Add(control); return control; }

    protected TextBox TextRow(string caption, string value)
    {
        var box = Input(new TextBox { Text = value, Dock = DockStyle.Fill, Margin = new Padding(3, 6, 3, 6) });
        Rows.Controls.Add(Caption(caption));
        Rows.Controls.Add(box);
        Rows.SetColumnSpan(box, 2);
        return box;
    }

    protected TextBox FolderRow(string caption, string value)
    {
        var box = Input(new TextBox { Text = value, Dock = DockStyle.Fill, Margin = new Padding(3, 6, 3, 6) });
        var browse = Input(new Button { Text = "Browse...", AutoSize = true });
        browse.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { SelectedPath = Directory.Exists(box.Text) ? box.Text : "" };
            if (dialog.ShowDialog(this) == DialogResult.OK) box.Text = dialog.SelectedPath;
        };
        Rows.Controls.Add(Caption(caption));
        Rows.Controls.Add(box);
        Rows.Controls.Add(browse);
        return box;
    }

    protected void WideRow(Control control)
    {
        Rows.Controls.Add(control);
        Rows.SetColumnSpan(control, 3);
    }

    protected void FinishLayout(params Button[] buttons)
    {
        var row = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 10, 0, 10) };
        foreach (var button in buttons) { button.AutoSize = true; row.Controls.Add(button); }
        row.Controls.Add(_cancel);
        WideRow(row);
        WideRow(_bar);
        WideRow(_status);
    }

    protected void Say(string text) => _status.Text = text;

    protected void Show(Progress progress)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            _bar.Value = Math.Clamp((int)(progress.Fraction * 1000), 0, 1000);
            _status.Text = progress.Text;
        });
    }

    protected async Task RunJobAsync(Func<CancellationToken, Task<string>> job)
    {
        if (_running != null) return;
        _running = new CancellationTokenSource();
        foreach (var control in _inputs) control.Enabled = false;
        _cancel.Enabled = true;
        var token = _running.Token;
        string message;
        try { message = await Task.Run(() => job(token)); }
        catch (OperationCanceledException) { message = "Stopped. Finished parts are kept, so you can carry on later."; }
        catch (LightException ex) { message = ex.Message; }
        catch (UnauthorizedAccessException ex) { message = "Windows blocked access to a file. Close anything using the game folder, then try again. (" + ex.Message + ")"; }
        catch (Exception ex) { message = "Something went wrong: " + ex.Message; }
        _running.Dispose();
        _running = null;
        foreach (var control in _inputs) control.Enabled = true;
        _cancel.Enabled = false;
        // After any progress messages still waiting in line.
        BeginInvoke(() => { Say(message); AfterJob(); });
    }

    protected virtual void AfterJob() { }
}

public sealed class InstallForm : JobForm
{
    private readonly TextBox _source, _target, _name;
    private readonly Button _play = new() { Text = "Play" };

    public InstallForm() : base("Stalker Light installer")
    {
        var last = Remembered.Load();
        _source = TextRow("Game link", last.Link);
        _target = FolderRow("Install to", last.Target);
        _name = TextRow("Player name", last.Name);
        var install = Input(new Button { Text = "Install or update" });
        install.Click += async (_, _) => await InstallAsync(repair: false);
        var fix = Input(new Button { Text = "Fix damaged files" });
        fix.Click += async (_, _) => await InstallAsync(repair: true);
        _play.Click += (_, _) =>
        {
            try { GameSetup.Play(_target.Text.Trim()); }
            catch (Exception ex) { Say("The game didn't start: " + ex.Message); }
        };
        _target.TextChanged += (_, _) => AfterJob();
        FinishLayout(install, Input(_play), fix);
        Say("Paste the game link you were sent, type your player name and press Install.");
        AfterJob();
    }

    private async Task InstallAsync(bool repair)
    {
        string source = _source.Text.Trim(), target = _target.Text.Trim(), name = _name.Text;
        if (source.Length == 0) { Say("Paste the game link you were sent first."); return; }
        if (LightInstaller.Problem(target) is { } problem) { Say(problem); return; }
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        await RunJobAsync(async token =>
        {
            // A folder works too, for testing a new copy before it is uploaded.
            using var web = WebSource.LooksLikeLink(source) ? new WebSource(source) : null;
            var from = web ?? (IPackSource)new FolderSource(source);
            var result = await new LightInstaller(from, target, Show).RunAsync(repair, token);
            GameSetup.Apply(target, result.Profile, name);
            new Remembered(source, target, name).Save();
            if (!GameSetup.HasRuntime()) Invoke(OfferRuntime);
            var ready = result.FilesWritten == 0 && result.FilesRemoved == 0 ? "You're up to date." : "Installed. The first start takes longer than usual.";
            try { Invoke(() => GameSetup.CreateShortcut(target)); }
            catch (Exception) { return ready + " The desktop shortcut couldn't be made, so use Play here."; }
            return ready + " Press Play, or use the Stalker Light shortcut on your desktop.";
        });
    }

    private void OfferRuntime()
    {
        const string text = "The game also needs Microsoft's Visual C++ Redistributable, which this PC doesn't have yet.\n\nOpen Microsoft's download now?";
        if (MessageBox.Show(this, text, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
            GameSetup.OpenRuntimeDownload();
    }

    protected override void AfterJob()
    {
        try { _play.Enabled = GameSetup.Installed(_target.Text.Trim()); }
        catch (ArgumentException) { _play.Enabled = false; }
    }
}

public sealed class MakeForm : JobForm
{
    private static readonly (string Text, TextureSize Size)[] Sizes =
    [
        ("Mix: 2K guns and hands, 1K outfits and world (recommended)", TextureSize.Mix),
        ("2K everything", TextureSize.TwoK),
        ("1K everything (smallest)", TextureSize.OneK),
        ("Original textures (largest)", TextureSize.Original)
    ];
    private readonly TextBox _source, _output;
    private readonly ComboBox _size;

    public MakeForm() : base("Make the light copy")
    {
        _source = FolderRow("Your install", @"C:\StalkerRomeo2");
        _output = FolderRow("Save copy to", @"C:\StalkerLightCopy");
        _size = Input(new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill });
        _size.Items.AddRange(Sizes.Select(s => (object)s.Text).ToArray());
        _size.SelectedIndex = 0;
        Rows.Controls.Add(new Label { Text = "Textures", AutoSize = true, Anchor = AnchorStyles.Left });
        Rows.Controls.Add(_size);
        Rows.SetColumnSpan(_size, 2);
        var make = Input(new Button { Text = "Make light copy" });
        make.Click += async (_, _) => await MakeAsync();
        FinishLayout(make);
        Say("Close the game and Mod Organizer first. Your install is only read, never changed.");
    }

    private async Task MakeAsync()
    {
        string source = _source.Text.Trim(), output = _output.Text.Trim();
        var size = Sizes[_size.SelectedIndex].Size;
        if (source.Length == 0 || output.Length == 0) { Say("Choose both folders first."); return; }
        await RunJobAsync(async token =>
        {
            var r = await new Packer(source, output, size, Show).RunAsync(token);
            return $"Done: {r.Mods} mods, {r.Files:N0} files.\n\n"
                + $"Installed size: {Packer.Gb(r.Installed)}\nSize to share: {Packer.Gb(r.Download)}\nParts made or changed this time: {r.NewPacks}\n\n"
                + $"Saved by smaller textures: {Packer.Gb(r.SavedByTextures)}\nSaved by leaving out replaced files: {Packer.Gb(r.Unused)}\n"
                + $"Saved by storing identical files once: {Packer.Gb(r.SavedByLinks)}";
        });
    }
}
