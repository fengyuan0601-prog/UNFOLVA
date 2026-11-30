namespace Ideorin.Archiver.Core;

public static class ArchiveFormats
{
    public static readonly string[] Extensions = [".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".tbz", ".tbz2", ".xz", ".txz", ".zst", ".zstd", ".tzst", ".001", ".r00"];
    public static readonly string[] CompoundTarExtensions = [".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst", ".tar.zstd"];
    public const string OpenFilter = "压缩包|*.zip;*.7z;*.rar;*.tar;*.gz;*.tgz;*.tar.bz2;*.tbz;*.tbz2;*.tar.xz;*.txz;*.tar.zst;*.tar.zstd;*.tzst;*.bz2;*.xz;*.zst;*.zstd;*.001;*.r00|所有文件|*.*";
    public static bool IsGzipTar(string path) => path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);
    public static string GzipOutputName(string source)
    {
        string name = Path.GetFileName(source);
        name = name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? name[..^3] : name + ".out";
        if (string.IsNullOrWhiteSpace(name)) name = "解压文件";
        SafeOutput.Normalize(name);
        return name;
    }
}
