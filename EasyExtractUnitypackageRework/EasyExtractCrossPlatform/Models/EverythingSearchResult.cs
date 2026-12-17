namespace EasyExtractCrossPlatform.Models;

public sealed class EverythingSearchResult
{
    public EverythingSearchResult(
        string name,
        string fullPath,
        bool isFolder,
        bool isFile,
        long? sizeBytes,
        DateTimeOffset? lastModifiedUtc)
    {
        Name = name;
        FullPath = fullPath;
        IsFolder = isFolder;
        IsFile = isFile;
        SizeBytes = sizeBytes;
        LastModifiedUtc = lastModifiedUtc;
    }

    public string Name { get; }

    public string FullPath { get; }

    public bool IsFolder { get; }

    public bool IsFile { get; }

    public long? SizeBytes { get; }

    public DateTimeOffset? LastModifiedUtc { get; }

    public string DirectoryPath => IsFolder
        ? FullPath
        : Path.GetDirectoryName(FullPath) ?? FullPath;

    public string KindLabel => IsFolder ? "Folder" : "File";

    public string SizeLabel => SizeBytes.HasValue
        ? FormatSize(SizeBytes.Value)
        : IsFolder
            ? "--"
            : "0 B";

    public string LastModifiedLabel => LastModifiedUtc.HasValue
        ? LastModifiedUtc.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
        : "Unknown";

    private static string FormatSize(long bytes)
    {
        return bytes < 0 ? "Unknown" : ByteSize.Format(bytes);
    }
}