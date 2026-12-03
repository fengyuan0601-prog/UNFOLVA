// SPDX-License-Identifier: MIT
using Ideorin.Archiver.Core;

namespace Ideorin.Archiver.App;

/// <summary>Index a single directory snapshot. Browsing a folder touches only its immediate children.</summary>
internal sealed class ArchiveCatalog
{
    internal sealed class DirectoryNode(string key)
    {
        internal string Key { get; } = key;
        internal List<DirectoryNode> Directories { get; } = [];
        internal List<ArchiveItem> Files { get; } = [];
        internal ArchiveItem? Entry { get; set; }
        internal long Bytes { get; set; }
        internal int FileCount { get; set; }
        internal int UnknownSizes { get; set; }
    }

    private readonly Dictionary<string, DirectoryNode> directories = new(StringComparer.Ordinal) { [""] = new("") };
    private readonly ArchiveItem[] items;
    public int DirectoryCount => directories.Count - 1;
    public DirectoryNode Root => directories[""];

    public ArchiveCatalog(ArchiveItem[] snapshot, CancellationToken cancellation = default)
    {
        items = snapshot;
        var created = new List<(DirectoryNode Child, DirectoryNode Parent)>();
        foreach (var item in snapshot)
        {
            cancellation.ThrowIfCancellationRequested();
            string key = item.Key.TrimEnd('/');
            if (item.Directory)
            {
                if (key.Length != 0) EnsureDirectory(key).Entry ??= item;
                continue;
            }
            var parent = EnsureDirectory(Parent(key));
            parent.Files.Add(item);
            if (item.Link) continue;
            parent.FileCount++;
            if (item.Size < 0) parent.UnknownSizes++;
            else parent.Bytes += item.Size;
        }
        for (int i = created.Count - 1; i >= 0; i--)
        {
            var (child, parent) = created[i];
            parent.Bytes += child.Bytes;
            parent.FileCount += child.FileCount;
            parent.UnknownSizes += child.UnknownSizes;
        }

        DirectoryNode EnsureDirectory(string path)
        {
            if (directories.TryGetValue(path, out var existing)) return existing;
            var missing = new Stack<string>();
            string key = path;
            while (!directories.TryGetValue(key, out existing)) { missing.Push(key); key = Parent(key); }
            while (missing.TryPop(out string? childKey))
            {
                var child = new DirectoryNode(childKey);
                directories.Add(childKey, child);
                existing.Directories.Add(child);
                created.Add((child, existing));
                existing = child;
            }
            return existing;
        }
    }

    private static string Parent(string key) => key[..Math.Max(0, key.LastIndexOf('/'))];
    private static string Name(string key) => key[(key.LastIndexOf('/') + 1)..];

    public FileRow[] Read(string folder, string query, int sort, CancellationToken token)
    {
        var result = new List<FileRow>();
        if (query.Length == 0)
        {
            if (!directories.TryGetValue(folder.TrimEnd('/'), out var node)) return [];
            foreach (var directory in node.Directories)
            {
                token.ThrowIfCancellationRequested();
                result.Add(new(Name(directory.Key), directory.Key, directory.Entry, directory));
            }
            foreach (var item in node.Files)
            {
                token.ThrowIfCancellationRequested();
                result.Add(new(Name(item.Key), item.Key, item, null));
            }
        }
        else
        {
            foreach (var directory in directories.Values)
            {
                token.ThrowIfCancellationRequested();
                if (directory.Key.Length > 0 && directory.Key.Contains(query, StringComparison.OrdinalIgnoreCase))
                    result.Add(new(directory.Key, directory.Key, directory.Entry, directory));
            }
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                if (!item.Directory && item.Key.Contains(query, StringComparison.OrdinalIgnoreCase))
                    result.Add(new(item.Key, item.Key, item, null));
            }
        }
        var grouped = result.OrderByDescending(x => x.Folder);
        var sorted = sort switch
        {
            1 => grouped.ThenByDescending(x => x.Name, StringComparer.CurrentCultureIgnoreCase),
            2 => grouped.ThenByDescending(x => x.Bytes).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase),
            3 => grouped.ThenByDescending(x => x.Timestamp).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => grouped.ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
        };
        return sorted.ToArray();
    }
}
