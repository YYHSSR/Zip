using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace QuickZip.Tests;

public static partial class AppTests
{
    private static string Repository([CallerFilePath] string file = "") => Path.GetDirectoryName(Path.GetDirectoryName(file))!;

    [GeneratedRegex("<uap:FileType>([^<]+)<")] private static partial Regex ManifestType();
    [GeneratedRegex("L\"(\\.[a-z0-9]+)\"")] private static partial Regex CommandType();

    [Test]
    public static void Format_lists_agree()
    {
        string manifest = File.ReadAllText(Path.Combine(Repository(), "shell", "AppxManifest.xml"));
        Check.Same(ArchiveFormat.ReadExtensions, ManifestType().Matches(manifest).Select(match => match.Groups[1].Value), "AppxManifest.xml");
        string command = File.ReadAllText(Path.Combine(Repository(), "shell", "ExplorerCommand.cpp"));
        int start = command.IndexOf("bool IsArchive(", StringComparison.Ordinal);
        string list = command[start..command.IndexOf("};", start, StringComparison.Ordinal)];
        Check.Same(ArchiveFormat.ReadExtensions, CommandType().Matches(list).Select(match => match.Groups[1].Value), "ExplorerCommand.cpp");
        Check.Same(ArchiveFormat.ReadExtensions, FileAssociation.Descriptions.Keys, "FileAssociation.Descriptions");
    }

    [Test]
    public static void Default_settings_target_the_right_installation()
    {
        Check.Equal("ms-settings:defaultapps?registeredAppUser=ZIP", FileAssociation.SettingsUri(false, null));
        Check.Equal("ms-settings:defaultapps?registeredAUMID=QuickZip.Desktop_test%21QuickZip",
            FileAssociation.SettingsUri(true, "QuickZip.Desktop_test!QuickZip"));
        Check.Equal("ms-settings:defaultapps", FileAssociation.SettingsUri(true, null));
    }

    [Test]
    public static async Task Background_queries_keep_order_and_cancel()
    {
        ArchiveItem[] items = Enumerable.Range(1, 5000)
            .Select(i => new ArchiveItem($"data/File{i}.txt", false, i, "", false))
            .Append(new ArchiveItem("info.md", false, 10, "", false)).ToArray();
        var contents = new ArchiveContents(items, default, default);
        var search = new ArchiveQuery(contents, contents.Root, "DATA/", 0, false);
        Check.True(search.IsLarge, "large search should run in the background");
        var rows = await Task.Run(() => search.Run(default));
        Check.Equal(5000, rows.Length);
        Check.Equal("File2.txt", rows[1].Name);
        Check.Equal("File10.txt", rows[9].Name);
        var bySize = search with { Column = 2, Descending = true };
        Check.Equal("File5000.txt", bySize.Run(default)[0].Name);
        var byType = search with { Column = 1, Text = "." };
        Check.Equal(5001, (await Task.Run(() => byType.Run(default))).Length);
        var byFolder = search with { Text = "", Descending = true };
        Check.Equal("data", byFolder.Run(default)[0].Name);
        using var stop = new CancellationTokenSource();
        using var enumerator = contents.Search("File", stop.Token).GetEnumerator();
        Check.True(enumerator.MoveNext(), "missing first result");
        stop.Cancel();
        await Check.Throws<OperationCanceledException>(() => Task.Run(() => enumerator.MoveNext()));
        await Check.Throws<OperationCanceledException>(() => Task.Run(() => search.Run(stop.Token)));
    }

    [Test]
    public static void Cleanup_only_removes_abandoned_work()
    {
        using var root = new TempDirectory();
        string Sample(bool marked, bool old)
        {
            string path = Path.Combine(root.Path, "QuickZip-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "data.txt"), "data");
            if (marked)
                File.WriteAllText(path + ".lease", "");
            if (old)
            {
                Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-8));
                if (marked)
                    File.SetLastWriteTimeUtc(path + ".lease", DateTime.UtcNow.AddDays(-8));
            }
            return path;
        }
        string stale = Sample(true, true), current = Sample(true, false), unrelated = Sample(false, true);
        using var active = new TempDirectory(root.Path);
        using var transferred = active.Transfer();
        active.Dispose();
        TempDirectory.CleanAbandoned(root.Path, DateTime.UtcNow.AddDays(-7));
        Check.True(!Directory.Exists(stale) && !File.Exists(stale + ".lease"), "stale work left behind");
        Check.True(Directory.Exists(current) && Directory.Exists(unrelated), "fresh or unmarked work removed");
        TempDirectory.CleanAbandoned(root.Path, DateTime.UtcNow.AddDays(1));
        Check.True(Directory.Exists(transferred.Path) && File.Exists(transferred.Path + ".lease"), "active work removed");
        transferred.Dispose();
        Check.True(!Directory.Exists(active.Path) && !File.Exists(active.Path + ".lease"), "lease not released");
        using var external = TempDirectory.ForExternalUse();
        Check.True(!File.Exists(external.Path + ".lease"), "external edits must not be scavenged");
    }

    [Test]
    public static void Volume_sizes_are_parsed()
    {
        foreach (var (text, expected) in new (string, long?)[] { ("不分卷", null), ("", null), ("100 MB", 100L << 20), ("100", 100L << 20),
            ("1.5GB", 3L << 29), ("700m", 700L << 20), ("64 KB", 64L << 10), ("4 GB", (1L << 32) - 1) })
        {
            Check.True(CompressionDialog.TryParseVolume(text, out long? bytes), text);
            Check.Equal(expected, bytes, text);
        }
        foreach (string text in new[] { "abc", "-5 MB", "1 KB", "0", "MB", "99999999 GB", "1e3" })
            Check.True(!CompressionDialog.TryParseVolume(text, out _), text + " was accepted");
    }

    [Test]
    public static async Task Folder_pane_keeps_its_width()
    {
        using var temp = new TempDirectory();
        string archive = Path.Combine(temp.Path, "a.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
            zip.CreateEntry("folder/file.txt");
        var widths = new List<int>();
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                for (int run = 0; run < 4; run++)
                {
                    using var form = new MainForm(archive) { Opacity = 0, ShowInTaskbar = false };
                    form.Show();
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var browser = Find<SplitContainer>(form);
                    while (!browser.Visible && clock.Elapsed.TotalSeconds < 15)
                    {
                        Application.DoEvents();
                        Thread.Sleep(10);
                    }
                    var list = Find<ListView>(browser);
                    Check.True(browser.Visible, "the archive did not open");
                    Check.True(list.Columns.Cast<ColumnHeader>().Sum(column => column.Width) <= list.ClientSize.Width, "columns are cut off");
                    for (int wait = 0; wait < 20; wait++)
                    {
                        Application.DoEvents();
                        Thread.Sleep(10);
                    }
                    const int horizontalScroll = 0x100000;
                    Check.True((GetWindowLong(list.Handle, -16) & horizontalScroll) == 0, "a horizontal scroll bar is showing");
                    // The user drags the pane once; every later launch must restore exactly that.
                    if (run == 1)
                        browser.SplitterDistance += 60;
                    widths.Add(browser.SplitterDistance);
                    form.Close();
                }
                Check.Equal(widths[0] + 60, widths[1]);
                Check.True(Math.Abs(widths[2] - widths[1]) <= 1 && widths[3] == widths[2], "widths: " + string.Join(", ", widths));
                done.SetResult();
            }
            catch (Exception error) { done.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(nint window, int index);

    private static T Find<T>(Control parent) where T : Control
    {
        var pending = new Queue<Control>([parent]);
        while (pending.TryDequeue(out Control? control))
        {
            if (control is T found)
                return found;
            foreach (Control child in control.Controls)
                pending.Enqueue(child);
        }
        throw new Exception(typeof(T).Name + " not found");
    }
}
