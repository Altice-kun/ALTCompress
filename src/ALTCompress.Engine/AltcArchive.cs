using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace ALTCompress.Engine;

public enum AltcCompressionLevel { Fast = 0, Normal = 1, Maximum = 2, Ultra = 3 }

/// <summary>
/// ALTCompress archive engine.
/// Version 2 uses a solid Brotli stream so repeated data across files can be shared.
/// Version 1 archives remain readable for backward compatibility.
/// </summary>
public static class AltcArchive
{
    private static readonly byte[] MagicV1 = Encoding.ASCII.GetBytes("ALTComp1");
    private static readonly byte[] MagicV2 = Encoding.ASCII.GetBytes("ALTComp2");
    private static readonly byte[] MagicV3 = Encoding.ASCII.GetBytes("ALTComp3");
    private const int BufferSize = 1024 * 1024;
    private const int MaxFileCount = 1_000_000;
    private const long MaxEntrySize = 1L << 50; // 1 PiB safety ceiling.

    public static async Task<ArchiveResult> CompressAsync(
        IEnumerable<string> inputPaths,
        string outputPath,
        bool includeMarkdown = false,
        bool includeText = false,
        IProgress<(int Done, int Total, string Current, long BytesDone, long BytesTotal)>? progress = null,
        CancellationToken cancellationToken = default,
        AltcCompressionLevel compressionLevel = AltcCompressionLevel.Maximum,
        long? targetArchiveBytes = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var collected = CollectFiles(inputPaths, cancellationToken);
        var excluded = collected.Where(x => IsExcluded(x.FullPath, includeMarkdown, includeText))
            .Select(x => x.ArchivePath).ToArray();
        var sources = collected.Where(x => !IsExcluded(x.FullPath, includeMarkdown, includeText)).ToList();
        if (sources.Count == 0)
            throw new InvalidOperationException("圧縮対象のファイルがありません。.md / .txt の除外設定も確認してください。");
        if (sources.Count > MaxFileCount) throw new InvalidOperationException("ファイル数が上限を超えています。");
        if (targetArchiveBytes is <= 0) throw new ArgumentOutOfRangeException(nameof(targetArchiveBytes), "目標サイズは1バイト以上にしてください。");

        string finalPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        string work = Path.Combine(Path.GetTempPath(), $"altc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        string bestArchive = Path.Combine(work, "best.altc");
        long bestBytes = long.MaxValue;
        AltcCompressionLevel bestLevel = compressionLevel;
        long originalTotal = sources.Sum(x => new FileInfo(x.FullPath).Length);
        var levels = targetArchiveBytes.HasValue
            ? compressionLevel switch
            {
                AltcCompressionLevel.Fast => new[] { AltcCompressionLevel.Fast, AltcCompressionLevel.Normal, AltcCompressionLevel.Maximum },
                AltcCompressionLevel.Normal => new[] { AltcCompressionLevel.Normal, AltcCompressionLevel.Maximum, AltcCompressionLevel.Ultra },
                AltcCompressionLevel.Maximum => new[] { AltcCompressionLevel.Maximum, AltcCompressionLevel.Ultra },
                _ => new[] { AltcCompressionLevel.Ultra }
            }
            : new[] { compressionLevel };

        try
        {
            foreach (var level in levels)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string candidate = Path.Combine(work, $"candidate-{(int)level}.altc");
                await BuildSolidArchiveAsync(sources, candidate, level, progress, cancellationToken);
                long size = new FileInfo(candidate).Length;
                if (size < bestBytes)
                {
                    bestBytes = size;
                    bestLevel = level;
                    File.Copy(candidate, bestArchive, true);
                }
                if (targetArchiveBytes.HasValue && size <= targetArchiveBytes.Value)
                    break;
            }

            string staging = finalPath + ".building";
            File.Copy(bestArchive, staging, true);
            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(staging, finalPath);
            var result = new ArchiveResult(finalPath, originalTotal, bestBytes, sources.Count, excluded)
            {
                TargetBytes = targetArchiveBytes,
                TargetReached = targetArchiveBytes.HasValue && bestBytes <= targetArchiveBytes.Value,
                UsedCompressionLevel = bestLevel.ToString()
            };
            return result;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    private static async Task BuildSolidArchiveAsync(
        List<SourceFile> sources, string archivePath, AltcCompressionLevel level,
        IProgress<(int Done, int Total, string Current, long BytesDone, long BytesTotal)>? progress, CancellationToken cancellationToken)
    {
        string tempPayload = archivePath + ".payload";
        try
        {
            var entries = new List<ArchiveEntry>(sources.Count);
            await using (var payload = new FileStream(tempPayload, FileMode.Create, FileAccess.Write,
                FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var compression = level switch
                {
                    AltcCompressionLevel.Fast => CompressionLevel.Fastest,
                    AltcCompressionLevel.Normal => CompressionLevel.Optimal,
                    _ => CompressionLevel.SmallestSize
                };
                Stream compressor = level == AltcCompressionLevel.Ultra
                    ? new ZstdSharp.CompressionStream(payload, 22)
                    : new BrotliStream(payload, compression, leaveOpen: true);
                using (compressor)
                {
                    byte[] buffer = new byte[BufferSize];
                    int done = 0;
                    long processedBytes = 0;
                    long totalBytes = sources.Sum(x => new FileInfo(x.FullPath).Length);
                    progress?.Report((0, sources.Count, "圧縮準備中", 0, totalBytes));
                    foreach (var source in sources)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        long length = 0;
                        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        await using (var input = new FileStream(source.FullPath, FileMode.Open, FileAccess.Read,
                            FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                        {
                            int read;
                            while ((read = await input.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
                            {
                                length = checked(length + read);
                                processedBytes = checked(processedBytes + read);
                                digest.AppendData(buffer, 0, read);
                                progress?.Report((done, sources.Count, source.ArchivePath, processedBytes, totalBytes));
                                await compressor.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            }
                        }
                        entries.Add(new ArchiveEntry(source.ArchivePath, length, digest.GetHashAndReset()));
                        progress?.Report((++done, sources.Count, source.ArchivePath, processedBytes, totalBytes));
                    }
                }
                await payload.FlushAsync(cancellationToken);
            }

            long compressedLength = new FileInfo(tempPayload).Length;
            await using var output = new FileStream(archivePath, FileMode.Create, FileAccess.Write,
                FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
            writer.Write(level == AltcCompressionLevel.Ultra ? MagicV3 : MagicV2);
            writer.Write(level == AltcCompressionLevel.Ultra ? 3 : 2);
            writer.Write(entries.Count);
            foreach (var entry in entries)
            {
                writer.Write(entry.Path);
                writer.Write(entry.OriginalLength);
                writer.Write(entry.Sha256);
            }
            writer.Write(compressedLength);
            writer.Flush();
            await using var payloadInput = new FileStream(tempPayload, FileMode.Open, FileAccess.Read,
                FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await payloadInput.CopyToAsync(output, BufferSize, cancellationToken);
            await output.FlushAsync(cancellationToken);
        }
        finally
        {
            if (File.Exists(tempPayload)) File.Delete(tempPayload);
        }
    }

    public static async Task<int> ExtractAsync(
        string archivePath,
        string destinationDirectory,
        IProgress<(int Done, int Total, string Current, long BytesDone, long BytesTotal)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string destination = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(destination);
        string rootPrefix = destination.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        await using var input = new FileStream(archivePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);

        byte[] magic = reader.ReadBytes(MagicV1.Length);
        int version = reader.ReadInt32();
        if (magic.SequenceEqual(MagicV1) && version == 1)
            return await ExtractV1Async(reader, input, destination, rootPrefix, progress, cancellationToken);
        if (magic.SequenceEqual(MagicV2) && version == 2)
            return await ExtractV2Async(reader, input, destination, rootPrefix, progress, cancellationToken);
        if (magic.SequenceEqual(MagicV3) && version == 3)
            return await ExtractV3Async(reader, input, destination, rootPrefix, progress, cancellationToken);
        throw new InvalidDataException("未対応または破損したALTCompress形式です。");
    }

    private static Task<int> ExtractV2Async(
        BinaryReader reader, FileStream input, string destination, string rootPrefix,
        IProgress<(int Done, int Total, string Current, long BytesDone, long BytesTotal)>? progress, CancellationToken token) =>
        ExtractSolidAsync(reader, input, destination, rootPrefix, progress, token, useZstandard: false);

    private static Task<int> ExtractV3Async(
        BinaryReader reader, FileStream input, string destination, string rootPrefix,
        IProgress<(int Done, int Total, string Current, long BytesDone, long BytesTotal)>? progress, CancellationToken token) =>
        ExtractSolidAsync(reader, input, destination, rootPrefix, progress, token, useZstandard: true);

    private static async Task<int> ExtractSolidAsync(
        BinaryReader reader, FileStream input, string destination, string rootPrefix,
        IProgress<(int Done, int Total, string Current, long BytesDone, long BytesTotal)>? progress,
        CancellationToken token, bool useZstandard)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > MaxFileCount) throw new InvalidDataException("ファイル数が不正です。");

        var entries = new List<ArchiveEntry>(count);
        for (int i = 0; i < count; i++)
        {
            string relative = reader.ReadString();
            long length = reader.ReadInt64();
            byte[] hash = reader.ReadBytes(32);
            ValidateEntry(relative, length, hash);
            entries.Add(new ArchiveEntry(relative, length, hash));
        }

        long compressedLength = reader.ReadInt64();
        if (compressedLength < 0 || compressedLength > input.Length - input.Position)
            throw new InvalidDataException("圧縮データのサイズが不正です。");

        long totalOutputBytes = entries.Aggregate(0L, (sum, entry) => checked(sum + entry.OriginalLength));
        long processedOutputBytes = 0;
        progress?.Report((0, count, "展開準備中", 0, totalOutputBytes));

        using var limited = new LimitedReadStream(input, compressedLength);
        using Stream decoder = useZstandard
            ? new ZstdSharp.DecompressionStream(limited)
            : new BrotliStream(limited, CompressionMode.Decompress, leaveOpen: true);
        byte[] buffer = new byte[BufferSize];

        for (int i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[i];
            string target = GetSafeTarget(destination, rootPrefix, entry.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string temp = target + ".altc-extracting";
            try
            {
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                    BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    long remaining = entry.OriginalLength;
                    while (remaining > 0)
                    {
                        int wanted = (int)Math.Min(buffer.Length, remaining);
                        int read = await decoder.ReadAsync(buffer.AsMemory(0, wanted), token);
                        if (read == 0) throw new InvalidDataException("圧縮データが途中で終了しました。");
                        digest.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), token);
                        remaining -= read;
                        processedOutputBytes = checked(processedOutputBytes + read);
                        progress?.Report((i, count, entry.Path, processedOutputBytes, totalOutputBytes));
                    }
                    if (!digest.GetHashAndReset().SequenceEqual(entry.Sha256))
                        throw new InvalidDataException($"SHA-256検証に失敗しました: {entry.Path}");
                }

                if (File.Exists(target)) File.Delete(target);
                File.Move(temp, target);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            progress?.Report((i + 1, count, entry.Path, processedOutputBytes, totalOutputBytes));
        }

        // A valid solid stream must contain exactly the declared file data.
        if (await decoder.ReadAsync(buffer.AsMemory(0, 1), token) != 0)
            throw new InvalidDataException("展開データに未登録の余分な内容があります。");
        decoder.Dispose();
        await limited.DrainAsync(token);
        if (input.Position != input.Length)
            throw new InvalidDataException("アーカイブ末尾に余分なデータがあります。");
        return count;
    }

    // Reader for archives created by ALTCompress v1.
    private static async Task<int> ExtractV1Async(
        BinaryReader reader, FileStream input, string destination, string rootPrefix,
        IProgress<(int Done, int Total, string Current, long BytesDone, long BytesTotal)>? progress, CancellationToken token)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > MaxFileCount) throw new InvalidDataException("ファイル数が不正です。");

        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            string relative = reader.ReadString();
            long originalLength = reader.ReadInt64();
            long compressedLength = reader.ReadInt64();
            byte[] expectedHash = reader.ReadBytes(32);
            ValidateEntry(relative, originalLength, expectedHash);
            if (compressedLength < 0 || compressedLength > input.Length - input.Position)
                throw new InvalidDataException("圧縮データのサイズが不正です。");

            string target = GetSafeTarget(destination, rootPrefix, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string temp = target + ".altc-extracting";
            try
            {
                using var limited = new LimitedReadStream(input, compressedLength);
                using var decoder = new BrotliStream(limited, CompressionMode.Decompress, leaveOpen: true);
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                    BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    byte[] buffer = new byte[BufferSize];
                    long written = 0;
                    int read;
                    while ((read = await decoder.ReadAsync(buffer.AsMemory(), token)) > 0)
                    {
                        written = checked(written + read);
                        if (written > originalLength) throw new InvalidDataException("展開データが宣言サイズを超えました。");
                        digest.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), token);
                        progress?.Report((i, count, relative, input.Position, input.Length));
                    }
                    if (written != originalLength) throw new InvalidDataException("展開後サイズが一致しません。");
                    if (!digest.GetHashAndReset().SequenceEqual(expectedHash))
                        throw new InvalidDataException($"SHA-256検証に失敗しました: {relative}");
                }
                await limited.DrainAsync(token);
                if (File.Exists(target)) File.Delete(target);
                File.Move(temp, target);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            progress?.Report((i + 1, count, relative, input.Position, input.Length));
        }

        if (input.Position != input.Length) throw new InvalidDataException("アーカイブ末尾に余分なデータがあります。");
        return count;
    }

    private static void ValidateEntry(string relative, long length, byte[] hash)
    {
        if (string.IsNullOrWhiteSpace(relative) || length < 0 || length > MaxEntrySize ||
            hash.Length != 32 || Path.IsPathRooted(relative) ||
            relative.Contains(':') || relative.Contains('\\'))
            throw new InvalidDataException("アーカイブ索引が不正です。");
    }

    private static string GetSafeTarget(string destination, string rootPrefix, string relative)
    {
        string normalized = relative.Replace('/', Path.DirectorySeparatorChar);
        string target = Path.GetFullPath(Path.Combine(destination, normalized));
        if (!target.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("展開先の外を指す不正なパスを検出しました。");
        return target;
    }

    private static bool IsExcluded(string path, bool includeMarkdown, bool includeText)
    {
        string ext = Path.GetExtension(path);
        return (!includeMarkdown && ext.Equals(".md", StringComparison.OrdinalIgnoreCase)) ||
               (!includeText && ext.Equals(".txt", StringComparison.OrdinalIgnoreCase));
    }

    private static List<SourceFile> CollectFiles(IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        var result = new List<SourceFile>();
        foreach (string raw in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string full = Path.GetFullPath(raw);
            if (File.Exists(full))
                result.Add(new SourceFile(full, Path.GetFileName(full)));
            else if (Directory.Exists(full))
            {
                string root = Directory.GetParent(full.TrimEnd(Path.DirectorySeparatorChar))?.FullName ?? full;
                foreach (string file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
                    result.Add(new SourceFile(file, relative));
                }
            }
            else throw new FileNotFoundException("入力ファイルまたはフォルダーが見つかりません。", full);
        }
        return result.GroupBy(x => x.ArchivePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First()).OrderBy(x => x.ArchivePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private sealed record SourceFile(string FullPath, string ArchivePath);
    private sealed record ArchiveEntry(string Path, long OriginalLength, byte[] Sha256);

    private sealed class LimitedReadStream(Stream inner, long remaining) : Stream
    {
        private long _remaining = remaining;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => remaining;
        public override long Position { get => remaining - _remaining; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            int read = inner.Read(buffer, offset, (int)Math.Min(count, _remaining));
            _remaining -= read;
            return read;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0) return 0;
            int read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken);
            _remaining -= read;
            return read;
        }
        public async Task DrainAsync(CancellationToken token)
        {
            byte[] buffer = new byte[81920];
            while (await ReadAsync(buffer.AsMemory(), token) > 0) { }
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { base.Dispose(disposing); }
    }
}
