using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace QuickZip.Tests;

public static class EngineTests
{
    private static readonly IProgress<JobProgress> Quiet = new Silent();
    private sealed class Silent : IProgress<JobProgress> { public void Report(JobProgress value) { } }

    /// <summary>A temporary folder with a small source tree that has Chinese names and an empty folder.</summary>
    private sealed class Work : IDisposable
    {
        private readonly TempDirectory temp = new();
        public string Root => temp.Path;
        public string Source => Path.Combine(Root, "资料 (1)");
        public Work()
        {
            Write("资料 (1)/说明.txt", "你好");
            Write("资料 (1)/sub/data.bin", new string('x', 5000));
            Directory.CreateDirectory(At("资料 (1)/空文件夹"));
        }
        public string At(string relative) => Path.Combine(Root, relative.Replace('/', '\\'));
        public string Write(string relative, string text)
        {
            string path = At(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }
        public void Dispose() => temp.Dispose();
    }

    private static Task<string> Pack(Work work, ArchiveFormat format, string name, string? password = null, bool names = false,
        long? volume = null, string[]? sources = null) => ArchiveEngine.CompressAsync(sources ?? [work.Source], work.At(name), format, 1,
            password, names, false, Quiet, default, volume);

    private static Task<ExtractResult> Unpack(string archive, string target, string? password = null, bool newFolder = false,
        bool smart = false, ConflictAction conflict = ConflictAction.Cancel, long? size = null)
    {
        var session = new ArchiveSession(archive);
        return ArchiveEngine.ExtractAsync(session, target, newFolder, null, password, null, Quiet, () => conflict, default, smart, size)
            .ContinueWith(task => { session.Dispose(); return task; }).Unwrap();
    }

    private static async Task<string[]> Names(string archive, string? password = null)
    {
        using var session = new ArchiveSession(archive);
        var items = await ArchiveEngine.ListAsync(session, null, password, Quiet, default);
        return items.Where(item => !item.Directory).Select(item => item.Path.Replace('\\', '/')).ToArray();
    }

    private static async Task Edit(string archive, string? password, bool encryptNames, bool writes,
        Func<ArchiveSession, EditOptions, Task> change)
    {
        using var session = new ArchiveSession(archive);
        var options = new EditOptions(null, password, encryptNames);
        var contents = await ArchiveEngine.ReadContentsAsync(session, null, password, Quiet, default);
        await ArchiveEngine.EditTransactionAsync(session, contents, options, writes, working => change(working, options), Quiet, default);
    }

    [Test]
    public static async Task Every_format_round_trips()
    {
        using var work = new Work();
        foreach (ArchiveFormat format in ArchiveFormat.All.Where(format => !format.SingleFile))
        {
            string archive = await Pack(work, format, "包" + format.Extension);
            string target = work.At("out" + format.Extension);
            await Unpack(archive, target);
            Check.Equal("你好", File.ReadAllText(Path.Combine(target, "资料 (1)", "说明.txt")), format.Label);
            Check.Equal(5000L, new FileInfo(Path.Combine(target, "资料 (1)", "sub", "data.bin")).Length, format.Label);
            Check.True(Directory.Exists(Path.Combine(target, "资料 (1)", "空文件夹")), format.Label + " lost the empty folder");
        }
    }

    [Test]
    public static async Task Single_file_formats_round_trip()
    {
        using var work = new Work();
        string source = work.Write("note.txt", "single");
        foreach (ArchiveFormat format in ArchiveFormat.All.Where(format => format.SingleFile))
        {
            string archive = await Pack(work, format, "note.txt" + format.Extension, sources: [source]);
            await Unpack(archive, work.At("out" + format.Extension));
            Check.Equal("single", File.ReadAllText(Path.Combine(work.At("out" + format.Extension), "note.txt")), format.Label);
        }
    }

    [Test]
    public static async Task Passwords_of_every_shape_work_in_7z()
    {
        using var work = new Work();
        string[] passwords = ["abc", "密码", " 前后 ", "a\"b", "back\\slash\\", "pä€$😀", "-p x"];
        for (int index = 0; index < passwords.Length; index++)
        {
            string archive = await Pack(work, ArchiveFormat.SevenZip, $"{index}.7z", passwords[index], names: true);
            Check.Equal(2, (await Names(archive, passwords[index])).Length, passwords[index]);
            await Unpack(archive, work.At("p" + index), passwords[index]);
            var missing = await Check.Throws<ArchiveException>(() => Names(archive));
            var wrong = await Check.Throws<ArchiveException>(() => Names(archive, "wrong"));
            Check.True(missing.NeedsPassword && wrong.NeedsPassword, "should ask for the password again");
        }
    }

    [Test]
    public static async Task Encrypted_zip_uses_aes_and_reports_a_wrong_password()
    {
        using var work = new Work();
        string archive = await Pack(work, ArchiveFormat.Zip, "secret.zip", "Abc 12~\"");
        await Unpack(archive, work.At("ok"), "Abc 12~\"");
        var wrong = await Check.Throws<ArchiveException>(() => Unpack(archive, work.At("bad"), "nope"));
        Check.True(wrong.NeedsPassword, "wrong password not recognised");
        Check.True(!Directory.Exists(work.At("bad")) || Directory.GetFileSystemEntries(work.At("bad")).Length == 0,
            "a failed extraction left files behind");
        using var zip = ZipFile.OpenRead(archive);
        Check.True(zip.Entries.Any(entry => entry.IsEncrypted), "entries are not encrypted");
    }

    [Test]
    public static async Task Damaged_archive_is_not_mistaken_for_a_wrong_password()
    {
        using var work = new Work();
        string archive = await Pack(work, ArchiveFormat.Zip, "broken.zip");
        File.WriteAllBytes(archive, File.ReadAllBytes(archive)[..60]);
        var error = await Check.Throws<ArchiveException>(() => Unpack(archive, work.At("x"), "some password"));
        Check.True(!error.NeedsPassword, "damage was reported as a password problem");
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int kind, nint buffer, int size, out int needed);

    private static string? CommandLine(Process process)
    {
        nint buffer = Marshal.AllocHGlobal(65536);
        try
        {
            // 60 is ProcessCommandLineInformation: a UNICODE_STRING followed by its characters.
            if (NtQueryInformationProcess(process.Handle, 60, buffer, 65536, out _) != 0)
                return null;
            return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, nint.Size), Marshal.ReadInt16(buffer) / 2);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [Test]
    public static async Task Password_never_reaches_the_command_line()
    {
        using var work = new Work();
        const string secret = "Visible-Secret-42";
        var random = new byte[60_000_000];
        new Random(1).NextBytes(random);
        File.WriteAllBytes(work.At("资料 (1)/big.bin"), random);
        Task<string> job = Pack(work, ArchiveFormat.SevenZip, "s.7z", secret);
        var seen = new List<string>();
        while (!job.IsCompleted)
        {
            foreach (Process process in Process.GetProcessesByName("7z"))
                using (process)
                    if (CommandLine(process) is string line && line.Contains(work.Root))
                        seen.Add(line);
            await Task.Delay(20);
        }
        await job;
        Check.True(seen.Count > 0, "the engine was never observed; the check proves nothing");
        Check.True(seen.All(line => !line.Contains(secret)), "the password is on the command line");
    }

    [Test]
    public static async Task Editing_keeps_other_entries_and_encryption()
    {
        using var work = new Work();
        work.Write("extra/新增.txt", "added");
        foreach (var (name, format, password) in new[] { ("e.zip", ArchiveFormat.Zip, null), ("e.7z", ArchiveFormat.SevenZip, "密\"码"),
            ("f.zip", ArchiveFormat.Zip, "Ascii 1"), ("e.tar", ArchiveFormat.All[2], (string?)null) })
        {
            bool names = password is not null && format == ArchiveFormat.SevenZip;
            string archive = await Pack(work, format, name, password, names);
            await Edit(archive, password, names, true, (session, options) => ArchiveEngine.AddFromDiskAsync(session,
                [work.At("extra/新增.txt")], "资料 (1)/sub", new HashSet<string>(["资料 (1)"]), new HashSet<string>(["data.bin"]), options, Quiet, default));
            Check.Same(["资料 (1)/说明.txt", "资料 (1)/sub/data.bin", "资料 (1)/sub/新增.txt"], await Names(archive, password), name);
            await Edit(archive, password, names, false, (session, options) => ArchiveEngine.RenameAsync(session,
                [("资料 (1)\\sub\\新增.txt", "资料 (1)\\sub\\改名.txt")], options, Quiet, default));
            await Edit(archive, password, names, false, (session, options) => ArchiveEngine.DeleteAsync(session,
                ["资料 (1)\\说明.txt"], options, Quiet, default));
            Check.Same(["资料 (1)/sub/data.bin", "资料 (1)/sub/改名.txt"], await Names(archive, password), name);
            await Unpack(archive, work.At("after-" + name), password);
            Check.Equal("added", File.ReadAllText(work.At($"after-{name}/资料 (1)/sub/改名.txt")), name);
            if (names)
                Check.True((await Check.Throws<ArchiveException>(() => Names(archive))).NeedsPassword, "file names became readable");
        }
    }

    [Test]
    public static async Task Failed_edit_leaves_the_archive_untouched()
    {
        using var work = new Work();
        string archive = await Pack(work, ArchiveFormat.Zip, "keep.zip");
        byte[] before = File.ReadAllBytes(archive);
        await Check.Throws<InvalidOperationException>(() => Edit(archive, null, false, true, async (session, options) =>
        {
            await ArchiveEngine.DeleteAsync(session, ["资料 (1)\\说明.txt"], options, Quiet, default);
            throw new InvalidOperationException();
        }));
        Check.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(archive)), "the original changed");
        Check.Same(["keep.zip"], Directory.GetFiles(work.Root).Select(Path.GetFileName)!, "leftovers");
        Check.Equal(0, Directory.GetDirectories(work.Root, ".QuickZip-*").Length, "staging folders left behind");
    }

    [Test]
    public static async Task Jar_can_be_edited_and_signatures_are_noticed()
    {
        using var work = new Work();
        string jar = work.At("app.jar");
        using (ZipArchive zip = ZipFile.Open(jar, ZipArchiveMode.Create))
            foreach (string entry in new[] { "META-INF/MANIFEST.MF", "a/B.class" })
                using (var writer = new StreamWriter(zip.CreateEntry(entry).Open()))
                    writer.Write(entry);
        using (var session = new ArchiveSession(jar))
        {
            Check.True(ArchiveEngine.CanModify(session), "jar is read-only");
            Check.True(!(await ArchiveEngine.ReadContentsAsync(session, null, null, Quiet, default)).IsSigned(jar), "unsigned jar looks signed");
        }
        await Edit(jar, null, false, true, (session, options) => ArchiveEngine.AddAsync(session, work.Source, ["说明.txt"], options, Quiet, default));
        // Java reads names as UTF-8. The order is 7-Zip's own: java -jar does not depend on it, JarInputStream does.
        using (ZipArchive zip = ZipFile.OpenRead(jar))
            Check.Same(["META-INF/MANIFEST.MF", "a/B.class", "说明.txt"], zip.Entries.Select(entry => entry.FullName));
        using (ZipArchive zip = ZipFile.Open(jar, ZipArchiveMode.Update))
            zip.CreateEntry("META-INF/KEY.SF");
        using (var session = new ArchiveSession(jar))
            Check.True((await ArchiveEngine.ReadContentsAsync(session, null, null, Quiet, default)).IsSigned(jar), "signature missed");
    }

    [Test]
    public static async Task Editing_a_zip_with_gbk_names_keeps_them_readable()
    {
        using var work = new Work();
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        string archive = work.At("旧.zip");
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create, System.Text.Encoding.GetEncoding(936)))
        {
            zip.CreateEntry("旧文件.txt");
            zip.CreateEntry("另一个.txt");
        }
        await EditWith(archive, 936, (session, options) => ArchiveEngine.AddAsync(session, work.Source, ["说明.txt"], options, Quiet, default));
        await EditWith(archive, 936, (session, options) => ArchiveEngine.RenameAsync(session, [("另一个.txt", "改名.txt")], options, Quiet, default));
        using var session = new ArchiveSession(archive);
        var items = await ArchiveEngine.ListAsync(session, 936, null, Quiet, default);
        Check.Same(["旧文件.txt", "改名.txt", "说明.txt"], items.Select(item => item.Path));
    }

    private static async Task EditWith(string archive, int codePage, Func<ArchiveSession, EditOptions, Task> change)
    {
        using var session = new ArchiveSession(archive);
        var options = new EditOptions(codePage, null, false);
        var contents = await ArchiveEngine.ReadContentsAsync(session, codePage, null, Quiet, default);
        await ArchiveEngine.EditTransactionAsync(session, contents, options, true, working => change(working, options), Quiet, default);
    }

    [Test]
    public static async Task Volumes_are_complete_and_never_overwrite()
    {
        using var work = new Work();
        var random = new byte[300_000];
        new Random(2).NextBytes(random);
        File.WriteAllBytes(work.At("资料 (1)/random.bin"), random);
        foreach (var format in new[] { ArchiveFormat.Zip, ArchiveFormat.SevenZip })
        {
            string first = await Pack(work, format, "v" + format.Extension, "pw", volume: 100_000);
            Check.Equal(work.At("v" + format.Extension + ".001"), first);
            string[] parts = Directory.GetFiles(work.Root, "v" + format.Extension + ".*");
            Check.True(parts.Length >= 3 && parts.All(part => new FileInfo(part).Length <= 100_000), "wrong volume sizes");
            await Unpack(first, work.At("joined" + format.Extension), "pw");
            Check.True(random.AsSpan().SequenceEqual(File.ReadAllBytes(work.At($"joined{format.Extension}/资料 (1)/random.bin"))), "content differs");
            await Check.Throws<ArchiveException>(() => Pack(work, format, "v" + format.Extension, volume: 100_000));
            Check.Equal(work.At("small" + format.Extension), await Pack(work, format, "small" + format.Extension, volume: 100_000_000));
        }
        await Check.Throws<ArchiveException>(() => Pack(work, ArchiveFormat.All[2], "t.tar", volume: 100_000));
    }

    [Test]
    public static async Task Later_volume_conflicts_rename_the_whole_set()
    {
        using var work = new Work();
        byte[] data = new byte[250_000];
        new Random(4).NextBytes(data);
        string source = work.At("sample.bin");
        File.WriteAllBytes(source, data);
        string existing = work.Write("sample.zip.002", "keep");
        var result = await ArchiveEngine.CompressEachAsync([source], work.Root, ArchiveFormat.Zip, 1,
            null, false, Quiet, default, 65_536);
        Check.Equal(work.At("sample (2).zip.001"), result.Single());
        Check.Equal("keep", File.ReadAllText(existing));
        Check.True(!File.Exists(work.At("sample.zip.001")), "partial set left behind");
        await Unpack(result.Single(), work.At("joined"));
        Check.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(work.At("joined/sample.bin"))), "wrong content");
        await Check.Throws<ArchiveException>(() => Pack(work, ArchiveFormat.Zip, "sample.zip",
            volume: 65_536, sources: [source]));
        Check.Equal("keep", File.ReadAllText(existing));
    }

    [Test]
    public static async Task Cancellation_before_merge_keeps_the_destination_unchanged()
    {
        using var work = new Work();
        string archive = await Pack(work, ArchiveFormat.Zip, "merge.zip",
            sources: [work.Write("a.txt", "new"), work.Write("b.txt", "other")]);
        string original = work.Write("out/a.txt", "old");
        using var session = new ArchiveSession(archive);
        using var stop = new CancellationTokenSource();
        await Check.Throws<OperationCanceledException>(() => ArchiveEngine.ExtractAsync(session, work.At("out"),
            false, null, null, null, Quiet, () => { stop.Cancel(); return ConflictAction.KeepBoth; }, stop.Token));
        Check.Same([original], Directory.GetFileSystemEntries(work.At("out")));
        Check.Equal("old", File.ReadAllText(original));
    }

    [Test]
    public static async Task Measured_size_matches_file_entries()
    {
        using var work = new Work();
        string note = work.Write("note.txt", "sample");
        foreach (var format in ArchiveFormat.All)
        {
            string archive = await Pack(work, format, "data" + format.Extension,
                sources: format.SingleFile ? [note] : [work.Source]);
            using var session = new ArchiveSession(archive);
            long? expected = session.IsCompressedTar ? null :
                (await ArchiveEngine.ListAsync(session, null, null, Quiet, default))
                .Where(item => !item.Directory).Sum(item => item.Size ?? 0);
            Check.Equal(expected, await ArchiveEngine.MeasureAsync(session, null, Quiet, default), format.Label);
        }
    }

    [Test]
    public static async Task Separate_archives_get_their_own_names()
    {
        using var work = new Work();
        string[] sources = [work.Source, work.Write("a.txt", "a"), work.Write("a.md", "b")];
        var created = await ArchiveEngine.CompressEachAsync(sources, work.Root, ArchiveFormat.Zip, 1, null, false, Quiet, default);
        Check.Same(["资料 (1).zip", "a.zip", "a (2).zip"], created.Select(Path.GetFileName)!);
        Check.Same(["a.md"], await Names(created[2]));
    }

    [Test]
    public static async Task Extraction_stops_early_when_the_disk_is_too_small()
    {
        using var work = new Work();
        string archive = await Pack(work, ArchiveFormat.Zip, "space.zip");
        using var session = new ArchiveSession(archive);
        long? size = await ArchiveEngine.MeasureAsync(session, null, Quiet, default);
        Check.Equal(5006L, size!.Value, "measured size");
        await Unpack(archive, work.At("fits"), size: size);
        var error = await Check.Throws<ArchiveException>(() => Unpack(archive, work.At("full"), size: long.MaxValue));
        Check.True(error.Message.Contains("磁盘空间不足"), error.Message);
        Check.True(!Directory.Exists(work.At("full")), "a folder was created anyway");
    }

    [Test]
    public static async Task Conflicts_and_smart_extraction()
    {
        using var work = new Work();
        string archive = await Pack(work, ArchiveFormat.Zip, "包.zip");
        var smart = await Unpack(archive, work.At("包"), newFolder: true, smart: true);
        Check.Equal(work.At("资料 (1) (2)"), smart.Directory, "a second wrapper folder;");
        var plain = await Unpack(archive, work.At("包"), newFolder: true);
        Check.Equal(work.At("包"), plain.Directory);
        Check.Equal(1, (await Unpack(archive, work.At("包"), conflict: ConflictAction.Skip)).Skipped);
        await Unpack(archive, work.At("包"), conflict: ConflictAction.KeepBoth);
        Check.Equal(2, Directory.GetDirectories(work.At("包")).Length);
    }
}
