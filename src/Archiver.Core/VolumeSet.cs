using System.Text.RegularExpressions;

namespace Ideorin.Archiver.Core;

public static partial class VolumeSet
{
    [GeneratedRegex(@"^(.*\.7z)\.(\d{3,6})$", RegexOptions.IgnoreCase)] private static partial Regex Seven();
    [GeneratedRegex(@"^(.*)\.part(\d{1,6})\.rar$", RegexOptions.IgnoreCase)] private static partial Regex Rar();
    [GeneratedRegex(@"^(.*)\.r(\d{2,})$", RegexOptions.IgnoreCase)] private static partial Regex OldRar();
    public static string Resolve(string file)
    {
        file = Path.GetFullPath(file);
        var m = Seven().Match(file);
        if (m.Success) return CheckNumbered(m, false);
        m = Rar().Match(file);
        if (m.Success) return CheckNumbered(m, true);
        m = OldRar().Match(file);
        if (m.Success)
        {
            string first = m.Groups[1].Value + ".rar";
            if (!File.Exists(first)) throw new ArchiveProblem("missing-volume", "缺少首卷：" + Path.GetFileName(first));
            return first;
        }
        if (!File.Exists(file)) throw new FileNotFoundException("找不到压缩包。", file);
        return file;
    }
    private static string CheckNumbered(Match m, bool rar)
    {
        string stem = m.Groups[1].Value, digits = m.Groups[2].Value;
        string Make(int n) => stem + (rar ? ".part" : ".") + n.ToString(new string('0', digits.Length)) + (rar ? ".rar" : "");
        string first = Make(1);
        if (!File.Exists(first)) throw new ArchiveProblem("missing-volume", "缺少首卷：" + Path.GetFileName(first));
        var regex = new Regex("^" + Regex.Escape(Path.GetFileName(stem)) + (rar ? @"\.part(\d+)\.rar$" : @"\.(\d+)$"), RegexOptions.IgnoreCase);
        var suffixes = Directory.EnumerateFiles(Path.GetDirectoryName(first)!).Select(Path.GetFileName)
            .Select(n => regex.Match(n!)).Where(x => x.Success).Select(x => x.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        int next = 1;
        while (suffixes.Contains(next.ToString(new string('0', digits.Length)))) next++;
        // A number as wide as the first volume's and beyond the unbroken run means one is missing. Wider numbers are
        // other files, such as a copy named with a date. The last missing volume can only be detected by the decoder.
        if (suffixes.Any(s => s.Length == digits.Length && int.Parse(s, System.Globalization.CultureInfo.InvariantCulture) > next))
            throw new ArchiveProblem("missing-volume", "缺少分卷：" + Path.GetFileName(Make(next)));
        return first;
    }
    public static string[] Distinct(IEnumerable<string> files) => files.Select(Resolve).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    /// <summary>Groups selections without opening or validating the volumes. Validation
    /// happens independently in each worker task, so one missing volume cannot prevent
    /// other archives from being queued.</summary>
    public static string[] GroupForBatch(IEnumerable<string> files)
    {
        var groups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            string path = Path.GetFullPath(file), first = path;
            var match = Seven().Match(path);
            if (match.Success) first = match.Groups[1].Value + "." + 1.ToString(new string('0', match.Groups[2].Value.Length));
            else
            {
                match = Rar().Match(path);
                if (match.Success) first = match.Groups[1].Value + ".part" + 1.ToString(new string('0', match.Groups[2].Value.Length)) + ".rar";
                else { match = OldRar().Match(path); if (match.Success) first = match.Groups[1].Value + ".rar"; }
            }
            // Keep the selected volume when its first volume is missing: Resolve can
            // then report the missing first volume instead of a generic missing file.
            if (!groups.ContainsKey(first)) groups.Add(first, File.Exists(first) ? first : path);
        }
        return groups.Values.ToArray();
    }
    public static string OutputName(string archive)
    {
        string n = Path.GetFileName(archive);
        var m = Seven().Match(n); if (m.Success) n = m.Groups[1].Value;
        m = Rar().Match(n); if (m.Success) return m.Groups[1].Value;
        foreach (var extension in ArchiveFormats.CompoundTarExtensions)
            if (n.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return n[..^extension.Length];
        return Path.GetFileNameWithoutExtension(n);
    }
}
