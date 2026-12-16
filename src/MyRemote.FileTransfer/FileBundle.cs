using System.Globalization;
using System.IO.Compression;

namespace MyRemote.FileTransfer;

public sealed record BundleResult(int Files, long Bytes, IReadOnlyList<string> Skipped);

/// <summary>
/// Packs copied files and folders into one compressed file for the transfer, and unpacks it safely on the other PC.
/// The other PC is never trusted: names are cleaned, nothing can land outside the destination folder, and the number of
/// files and the unpacked size are limited while unpacking (not by what the archive claims).
/// </summary>
public static class FileBundle
{
    public const int MaxEntries = 50_000;
    public const long MaxUnpackedBytes = FileTransferService.MaxFileSizeBytes;
    private const int MaxDepth = 64;

    /// <summary>Files that cannot be read (locked, no access) and links are left out and listed in the result.</summary>
    public static BundleResult Pack(IEnumerable<string> paths, string bundlePath, Action<int>? filesDone = null, CancellationToken ct = default)
    {
        var skipped = new List<string>();
        int entries = 0, files = 0;
        long bytes = 0;
        var usedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var zip = new ZipArchive(new FileStream(bundlePath, FileMode.CreateNew, FileAccess.Write), ZipArchiveMode.Create);
        foreach (var path in paths)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var name = Path.GetFileName(full);
            if (name.Length == 0 || !usedRoots.Add(name)) { skipped.Add(path); continue; } // a whole drive, or the same name twice
            Add(full, name, 0);
        }
        return new BundleResult(files, bytes, skipped);

        void Add(string full, string entryName, int depth)
        {
            ct.ThrowIfCancellationRequested();
            FileAttributes attributes;
            try { attributes = File.GetAttributes(full); }
            catch (Exception ex) when (IsFileProblem(ex)) { skipped.Add(full); return; }
            if ((attributes & FileAttributes.ReparsePoint) != 0 || depth > MaxDepth) { skipped.Add(full); return; } // links could lead anywhere
            if (++entries > MaxEntries) throw new InvalidOperationException($"Too many files (more than {MaxEntries:N0}). Copy a smaller folder or zip it first.");

            if ((attributes & FileAttributes.Directory) != 0)
            {
                string[] children;
                try { children = Directory.GetFileSystemEntries(full); }
                catch (Exception ex) when (IsFileProblem(ex)) { skipped.Add(full); return; }
                zip.CreateEntry(entryName + "/");
                foreach (var child in children) Add(child, entryName + "/" + Path.GetFileName(child), depth + 1);
                return;
            }

            FileStream source;
            try { source = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (Exception ex) when (IsFileProblem(ex)) { skipped.Add(full); return; }
            using (source)
            {
                var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
                var changed = File.GetLastWriteTime(full);
                if (changed.Year is >= 1980 and <= 2107) entry.LastWriteTime = changed;
                using var target = entry.Open();
                var buffer = new byte[128 * 1024];
                int read;
                while ((read = source.Read(buffer)) > 0) // a file that fails half-way must fail the copy, not arrive cut off
                {
                    ct.ThrowIfCancellationRequested();
                    bytes += read;
                    if (bytes > MaxUnpackedBytes) throw new InvalidOperationException("More than 2 GB were copied. Copy less at a time.");
                    target.Write(buffer, 0, read);
                }
            }
            files++;
            filesDone?.Invoke(files);
        }
    }

    /// <summary>Unpacks into a new folder and returns the top-level files and folders. Deletes everything again on any problem.</summary>
    public static IReadOnlyList<string> Unpack(string bundlePath, string newFolder, CancellationToken ct = default)
    {
        if (Directory.Exists(newFolder)) throw new IOException("The destination folder already exists.");
        Directory.CreateDirectory(newFolder);
        try
        {
            var root = Path.GetFullPath(newFolder) + Path.DirectorySeparatorChar;
            long bytes = 0;
            using var zip = ZipFile.OpenRead(bundlePath);
            if (zip.Entries.Count > MaxEntries) throw new InvalidDataException("The transfer contains too many files.");
            var buffer = new byte[128 * 1024];
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                bool isFolder = entry.FullName.EndsWith('/');
                var parts = entry.FullName.TrimEnd('/').Split('/');
                if (parts.Length > MaxDepth + 2) throw new InvalidDataException("The transfer contains folders that are nested too deeply.");
                var target = Path.GetFullPath(Path.Combine(root, Path.Combine([.. parts.Select(SafePart)])));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The transfer contains an unsafe path.");
                if (isFolder) { Directory.CreateDirectory(target); continue; }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using (var source = entry.Open())
                using (var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
                {
                    int read;
                    while ((read = source.Read(buffer)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        bytes += read;
                        if (bytes > MaxUnpackedBytes) throw new InvalidDataException("The transfer is larger than allowed when unpacked.");
                        file.Write(buffer, 0, read);
                    }
                }
                FileTransferService.ApplyMarkOfTheWeb(target); // first: it changes the file's date
                try { File.SetLastWriteTime(target, entry.LastWriteTime.LocalDateTime); }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { /* keeps today's date */ }
            }
            return Directory.GetFileSystemEntries(newFolder);
        }
        catch
        {
            try { Directory.Delete(newFolder, recursive: true); } catch (Exception ex) when (IsFileProblem(ex)) { /* removed later by the cleanup */ }
            throw;
        }
    }

    /// <summary>One file or folder name from the other PC, made harmless: no path parts, streams, device names or invisible characters.</summary>
    public static string SafePart(string? part)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = string.Concat((part ?? "").Select(c =>
            invalid.Contains(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format ? '_' : c));
        name = name.TrimEnd('.', ' ');
        if (name.Length == 0) return "_"; // includes "." and ".."
        if (name.Length > 240) name = name[..200] + Path.GetExtension(name)[..Math.Min(Path.GetExtension(name).Length, 20)];
        var stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        bool reserved = stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                        (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                         (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³'));
        return reserved ? "_" + name : name;
    }

    /// <summary>"a.txt, b.txt and 3 more", safe to show for names from the other PC.</summary>
    public static string Describe(IReadOnlyList<string?>? names, int count)
    {
        var shown = (names ?? []).Take(3).Select(SafePart).Select(n => n.Length > 60 ? n[..57] + "…" : n).ToList();
        if (shown.Count == 0) return "files";
        int more = Math.Max(count, names!.Count) - shown.Count;
        return string.Join(", ", shown) + (more > 0 ? $" and {more:N0} more" : "");
    }

    private static bool IsFileProblem(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
