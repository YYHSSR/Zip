using System.Runtime.InteropServices;

namespace QuickZip;

/// <summary>One immutable snapshot of the requested rows. Never accesses the window or its image list.</summary>
internal sealed record ArchiveQuery(ArchiveContents Contents, ArchiveFolder Folder, string Text, int Column, bool Descending)
{
    public bool IsLarge => (Text.Length > 0 ? Contents.TotalEntries : Folder.Folders.Count + Folder.Files.Count) >= 2048;

    public ArchiveRow[] Run(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IEnumerable<ArchiveRow> source = Text.Length > 0 ? Contents.Search(Text, token) :
            Folder.Folders.Values.Select(child => child.AsRow()).Concat(Folder.Files);
        var rows = source.ToArray();
        token.ThrowIfCancellationRequested();
        var comparer = StringComparer.CurrentCultureIgnoreCase;
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string TypeName(ArchiveRow row)
        {
            if (row.Folder is not null)
                return "";
            var extension = Path.GetExtension(row.Name.AsSpan());
            if (extension.Length < 2)
                extension = ".";
            var lookup = types.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(extension, out var known))
                return known;
            string key = extension.ToString();
            var (_, type) = Native.ShellInfo("file" + key, false, withIcon: false);
            return types[key] = ShellIcons.DisplayType(key, false, type);
        }

        int Compare(ArchiveRow left, ArchiveRow right)
        {
            token.ThrowIfCancellationRequested();
            int group = (left.Folder is null).CompareTo(right.Folder is null);
            if (group != 0)
                return group;
            int order = Column switch
            {
                1 => comparer.Compare(TypeName(left), TypeName(right)),
                2 => Nullable.Compare(left.Item?.Size, right.Item?.Size),
                3 => StringComparer.Ordinal.Compare(left.Item?.Modified, right.Item?.Modified),
                _ => StrCmpLogicalW(left.Name, right.Name)
            };
            if (order == 0)
                order = StrCmpLogicalW(left.Path, right.Path);
            return Descending ? -Math.Sign(order) : order;
        }

        try { Array.Sort(rows, Compare); }
        catch (InvalidOperationException error) when (error.InnerException is OperationCanceledException && token.IsCancellationRequested)
        {
            // Array.Sort wraps exceptions thrown by its comparison delegate.
            throw new OperationCanceledException(token);
        }
        return rows;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string left, string right);
}
