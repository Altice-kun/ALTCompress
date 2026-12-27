namespace ALTCompress.Engine;

public sealed record ArchiveResult(
    string OutputPath,
    long OriginalBytes,
    long ArchiveBytes,
    int FileCount,
    IReadOnlyList<string> ExcludedFiles)
{
    public double ReductionPercent => OriginalBytes == 0
        ? 0
        : (1.0 - (double)ArchiveBytes / OriginalBytes) * 100.0;
}
