namespace QuickZip;

internal sealed class CompressionDialog : Form
{
    private readonly string[] sources;
    private readonly ComboBox formats = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly ComboBox levels = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly TextBox output = new() { Dock = DockStyle.Fill };
    private readonly TextBox password = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
    private readonly CheckBox encryptNames = new() { Text = "同时加密文件名", AutoSize = true };
    private readonly CheckBox reveal = new() { Text = "显示", AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly CheckBox separate = new() { Text = "每个项目单独压缩", AutoSize = true };
    private readonly ComboBox volumes = new() { DropDownStyle = ComboBoxStyle.DropDown, Dock = DockStyle.Fill };
    private readonly ArchiveFormat[] available;
    private readonly JobStatus jobStatus = new();
    private readonly Button start = new() { Text = "开始压缩", AutoSize = true, MinimumSize = new(96, 30) };
    private readonly Button browse = new() { Text = "浏览…", Dock = DockStyle.Fill };
    private readonly Button close = new() { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new(76, 30) };
    private string? lastSuggested;

    public CompressionDialog(string[] sources, bool preferOther = false)
    {
        this.sources = sources;
        available = ArchiveFormat.All.Where(format => !format.SingleFile || sources.Length == 1 && File.Exists(sources[0]))
            .ToArray();
        Text = "压缩文件";
        Font = SystemFonts.MessageBoxFont!;
        StartPosition = FormStartPosition.CenterParent;
        Icon = ZipWindow.Icon;
        MinimumSize = new(560, 400);
        ClientSize = new(670, 390);
        MaximizeBox = false;
        MinimizeBox = false;
        BrowserAppearance.Apply(this);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new(18), ColumnCount = 3, RowCount = 9
        };
        layout.ColumnStyles.Add(new(SizeType.Absolute, 90));
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new(SizeType.Absolute, 88));
        layout.RowStyles.Add(new(SizeType.Absolute, 36));
        for (int i = 0; i < 6; i++)
            layout.RowStyles.Add(new(SizeType.Absolute, 34));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.Absolute, 42));

        var heading = new Label { Text = $"压缩 {sources.Length} 个项目", AutoSize = true, Font = new(Font, FontStyle.Bold) };
        layout.Controls.Add(heading, 0, 0);
        layout.SetColumnSpan(heading, 3);
        AddField("格式", formats, 1);
        AddField("压缩级别", levels, 2);
        AddField("保存到", output, 3);
        AddField("分卷大小", volumes, 4);
        AddField("密码", password, 5);
        layout.Controls.Add(reveal, 2, 5);
        var options = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = new(0) };
        options.Controls.AddRange([encryptNames, separate]);
        layout.Controls.Add(options, 1, 6);
        separate.Visible = sources.Length > 1;
        separate.CheckedChanged += (_, _) => SeparateChanged();
        reveal.CheckedChanged += (_, _) => password.UseSystemPasswordChar = !reveal.Checked;
        volumes.Items.AddRange([NoVolumes, "10 MB", "100 MB", "700 MB", "1 GB", "4 GB"]);
        volumes.SelectedIndex = 0;

        jobStatus.Dock = DockStyle.None;
        jobStatus.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        jobStatus.Height = 36;
        layout.Controls.Add(jobStatus, 0, 7);
        layout.SetColumnSpan(jobStatus, 3);
        browse.Click += (_, _) => Browse();
        layout.Controls.Add(browse, 2, 3);
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
        buttons.Controls.Add(start);
        buttons.Controls.Add(close);
        layout.Controls.Add(buttons, 0, 8);
        layout.SetColumnSpan(buttons, 3);
        Controls.Add(layout);
        AcceptButton = start;
        CancelButton = close;

        formats.Items.AddRange(available);
        levels.Items.AddRange(["快速", "标准", "最高"]);
        levels.SelectedIndex = Math.Clamp(AppSettings.Current.CompressionLevel, 0, 2);
        formats.SelectedIndexChanged += (_, _) => FormatChanged();
        password.TextChanged += (_, _) => UpdateEncryption();
        formats.SelectedIndex = preferOther ? 3 : 0;
        start.Click += async (_, _) => await CompressAsync();
        FormClosing += (_, args) =>
        {
            if (!jobStatus.IsRunning)
                return;
            args.Cancel = true;
            jobStatus.Cancel();
        };

        void AddField(string name, Control control, int row)
        {
            layout.Controls.Add(new Label { Text = name, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
            layout.Controls.Add(control, 1, row);
        }
    }

    private const string NoVolumes = "不分卷";

    /// <summary>Reads "100 MB", "1.5GB" or plain megabytes. False when the text is not a usable size.</summary>
    internal static bool TryParseVolume(string text, out long? bytes)
    {
        bytes = null;
        text = text.Trim();
        if (text.Length == 0 || text == NoVolumes)
            return true;
        string number = text.TrimEnd('B', 'b').TrimEnd();
        long unit = 1L << 20;
        if (number.Length > 0 && "KkMmGg".Contains(number[^1]))
        {
            unit = char.ToUpperInvariant(number[^1]) switch { 'K' => 1L << 10, 'G' => 1L << 30, _ => 1L << 20 };
            number = number[..^1].TrimEnd();
        }
        if (!decimal.TryParse(number, System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out decimal amount) || amount > 1_000_000)
            return false;
        decimal size = amount * unit;
        // Smaller volumes would scatter an archive over thousands of files.
        if (size < 64 * 1024)
            return false;
        // FAT32 cannot hold a file of exactly 4 GiB.
        bytes = (long)size == 1L << 32 ? (1L << 32) - 1 : (long)size;
        return true;
    }

    private ArchiveFormat Format => (ArchiveFormat)formats.SelectedItem!;

    internal static string SuggestedPath(string[] items, ArchiveFormat format)
    {
        string parent = Path.GetDirectoryName(items[0]) ?? Path.GetPathRoot(items[0])!;
        string name = items.Length == 1 ? Path.GetFileName(items[0]) : Path.GetFileName(parent);
        if (items.Length == 1 && File.Exists(items[0]) && !format.SingleFile)
            name = Path.GetFileNameWithoutExtension(name);
        return Path.Combine(parent, (string.IsNullOrWhiteSpace(name) ? "压缩包" : name) + format.Extension);
    }

    private void SeparateChanged()
    {
        output.Text = separate.Checked ? Path.GetDirectoryName(Path.GetFullPath(sources[0]))
            : SuggestedPath(sources, Format);
        lastSuggested = output.Text;
    }

    private void FormatChanged()
    {
        volumes.Enabled = Format.CanSplit;
        if (!volumes.Enabled)
            volumes.SelectedIndex = 0;
        if (separate.Checked)
        {
            UpdateAvailability();
            return;
        }
        string suggested = SuggestedPath(sources, Format);
        if (lastSuggested is not null && output.Text != lastSuggested)
        {
            string? previous = available.Select(f => f.Extension).OrderByDescending(ext => ext.Length)
                .FirstOrDefault(ext => output.Text.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
            if (previous is not null)
                output.Text = output.Text[..^previous.Length] + Format.Extension;
        }
        else
            output.Text = suggested;
        lastSuggested = suggested;
        UpdateAvailability();
    }

    private void UpdateAvailability()
    {
        levels.Enabled = Format.Type != "tar" || Format.Filter is not null;
        password.Enabled = Format.Type is "zip" or "7z";
        reveal.Enabled = password.Enabled;
        if (!password.Enabled)
            password.Clear();
        UpdateEncryption();
    }

    private void UpdateEncryption()
    {
        encryptNames.Enabled = Format == ArchiveFormat.SevenZip && password.TextLength > 0;
        if (!encryptNames.Enabled)
            encryptNames.Checked = false;
    }

    private void Browse()
    {
        if (separate.Checked)
        {
            using var folder = new FolderBrowserDialog
            {
                Description = "选择保存位置", UseDescriptionForTitle = true, InitialDirectory = output.Text
            };
            if (folder.ShowDialog(this) == DialogResult.OK)
                output.Text = folder.SelectedPath;
            return;
        }
        using var picker = new SaveFileDialog
        {
            Title = "保存压缩包", Filter = $"{Format.Label}|*{Format.Extension}",
            AddExtension = false, OverwritePrompt = false, FileName = output.Text
        };
        if (picker.ShowDialog(this) == DialogResult.OK)
            output.Text = picker.FileName;
    }

    private async Task CompressAsync()
    {
        int[] presets = [1, 5, 9];
        string target = output.Text.Trim();
        if (target.Length == 0)
        {
            MessageBox.Show(this, "请输入保存路径。", "ZIP");
            return;
        }
        if (!TryParseVolume(volumes.Text, out long? volume))
        {
            MessageBox.Show(this, "分卷大小无效。请输入 64 KB 以上的大小，例如 100 MB 或 1.5 GB。", "ZIP");
            volumes.Focus();
            return;
        }
        bool each = separate.Checked;
        if (!each && !target.EndsWith(Format.Extension, StringComparison.OrdinalIgnoreCase))
            target += Format.Extension;
        ArchiveFormat format = Format;
        int level = presets[levels.SelectedIndex];
        string? secret = password.TextLength == 0 ? null : password.Text;
        bool protectNames = encryptNames.Checked;
        start.Enabled = close.Enabled = formats.Enabled = browse.Enabled = output.Enabled = false;
        levels.Enabled = password.Enabled = encryptNames.Enabled = volumes.Enabled = separate.Enabled = reveal.Enabled = false;
        var result = await jobStatus.RunAsync(async (progress, token) =>
        {
            if (!each)
                return $"已创建压缩包\n{await ArchiveEngine.CompressAsync(sources, target, format, level, secret, protectNames, false, progress, token, volume)}";
            var created = await ArchiveEngine.CompressEachAsync(sources, target, format, level, secret, protectNames, progress, token, volume);
            return $"已创建 {created.Count} 个压缩包\n{target}";
        });
        start.Enabled = close.Enabled = formats.Enabled = browse.Enabled = output.Enabled = true;
        separate.Enabled = true;
        volumes.Enabled = format.CanSplit;
        UpdateAvailability();
        if (result.Error is not null)
            JobDialog.ShowError(this, result.Error);
        else if (!result.Cancelled)
        {
            MessageBox.Show(this, result.Value, "ZIP", MessageBoxButtons.OK, MessageBoxIcon.Information);
            DialogResult = DialogResult.OK;
        }
    }
}
