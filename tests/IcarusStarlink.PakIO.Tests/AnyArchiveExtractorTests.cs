using IcarusStarlink.PakIO.Container;

namespace IcarusStarlink.PakIO.Tests;

public class AnyArchiveExtractorTests
{
    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"IcarusStarlink.Tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void ExtractToDirectory_RealZip_ReproducesFileTreeAndContent()
    {
        var zipPath = Path.Combine(Path.GetTempPath(), $"IcarusStarlink.Tests.{Guid.NewGuid():N}.zip");
        var destDir = CreateTempDirectory();
        try
        {
            using (var archive = new System.IO.Compression.ZipArchive(File.Create(zipPath), System.IO.Compression.ZipArchiveMode.Create))
            {
                var e1 = archive.CreateEntry("readme.txt");
                using (var s = e1.Open()) { s.Write("hello"u8); }
                var e2 = archive.CreateEntry("Mods/Sub/data.bin");
                using (var s = e2.Open()) { s.Write([1, 2, 3, 4]); }
            }

            AnyArchiveExtractor.ExtractToDirectory(zipPath, destDir);

            Assert.Equal("hello", File.ReadAllText(Path.Combine(destDir, "readme.txt")));
            Assert.Equal<byte>([1, 2, 3, 4], File.ReadAllBytes(Path.Combine(destDir, "Mods", "Sub", "data.bin")));
        }
        finally
        {
            File.Delete(zipPath);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    public void ExtractToDirectory_ZipWithBackslashTerminatedDirectoryEntry_SkipsItInsteadOfThrowing()
    {
        // Real-world shape, found live: PowerShell's Compress-Archive cmdlet writes a directory
        // entry as e.g. "BP\Objects\" (backslash-terminated), not the ZIP spec's own forward-slash
        // convention — a plain EndsWith('/') check let this fall through as if it were a real file.
        var zipPath = Path.Combine(Path.GetTempPath(), $"IcarusStarlink.Tests.{Guid.NewGuid():N}.zip");
        var destDir = CreateTempDirectory();
        try
        {
            using (var archive = new System.IO.Compression.ZipArchive(File.Create(zipPath), System.IO.Compression.ZipArchiveMode.Create))
            {
                archive.CreateEntry("BP\\Objects\\");
                var e1 = archive.CreateEntry("BP\\Objects\\real.bin");
                using (var s = e1.Open()) { s.Write([9, 9, 9]); }
            }

            AnyArchiveExtractor.ExtractToDirectory(zipPath, destDir);

            Assert.Equal<byte>([9, 9, 9], File.ReadAllBytes(Path.Combine(destDir, "BP", "Objects", "real.bin")));
        }
        finally
        {
            File.Delete(zipPath);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    public void ExtractToDirectory_ZipWithZipSlipEntry_ThrowsFormatExceptionInsteadOfEscaping()
    {
        var zipPath = Path.Combine(Path.GetTempPath(), $"IcarusStarlink.Tests.{Guid.NewGuid():N}.zip");
        var destDir = CreateTempDirectory();
        try
        {
            using (var archive = new System.IO.Compression.ZipArchive(File.Create(zipPath), System.IO.Compression.ZipArchiveMode.Create))
            {
                var evil = archive.CreateEntry("../../../../Windows/System32/evil.dll");
                using var s = evil.Open();
                s.Write([1, 2, 3]);
            }

            Assert.Throws<FormatException>(() => AnyArchiveExtractor.ExtractToDirectory(zipPath, destDir));
        }
        finally
        {
            File.Delete(zipPath);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    public void ExtractToDirectory_NotARecognizedArchive_ThrowsFormatException()
    {
        var path = Path.Combine(Path.GetTempPath(), $"IcarusStarlink.Tests.{Guid.NewGuid():N}.bin");
        var destDir = CreateTempDirectory();
        try
        {
            File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8]);
            Assert.Throws<FormatException>(() => AnyArchiveExtractor.ExtractToDirectory(path, destDir));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(destDir, recursive: true);
        }
    }

    /// <summary>
    /// 7z and RAR headers hold sizes as unsigned 64-bit numbers, which SharpCompress
    /// hands back as a long — a crafted one reads negative. Charged as-is, an empty entry declaring
    /// a huge negative size gave the whole budget back and the rest of the archive could unpack far
    /// past the 1 GB cap.
    /// </summary>
    [Fact]
    public void SizeBudget_NegativeDeclaredSize_IsRefusedInsteadOfGivingTheBudgetBack()
    {
        var budget = new ExmodSizeBudget("Archive");

        Assert.Throws<FormatException>(() => budget.Charge("entry 'empty'", long.MinValue / 2));
    }

    [Fact]
    public void ExtractToDirectory_ZipEntryOverTheSizeLimit_ThrowsInsteadOfFullyDecompressingIt()
    {
        var zipPath = Path.Combine(Path.GetTempPath(), $"IcarusStarlink.Tests.{Guid.NewGuid():N}.zip");
        var destDir = CreateTempDirectory();
        try
        {
            const long cap = 1_000_000;
            using (var archive = new System.IO.Compression.ZipArchive(File.Create(zipPath), System.IO.Compression.ZipArchiveMode.Create))
            {
                var bigEntry = archive.CreateEntry("huge.bin", System.IO.Compression.CompressionLevel.SmallestSize);
                using var bigStream = bigEntry.Open();
                bigStream.Write(new byte[cap + 1]);
            }

            Assert.Throws<FormatException>(() => AnyArchiveExtractor.ExtractToDirectory(zipPath, destDir, cap));
        }
        finally
        {
            File.Delete(zipPath);
            Directory.Delete(destDir, recursive: true);
        }
    }

    /// <summary>
    /// Regression: a Nexus download whose .pak is over 200 MB (a helicopter mod) was refused with
    /// "exceeding the 200,000,000 byte limit", while the same .pak dragged in on its own imported.
    /// A file in a download may be as big as a .pak imported on its own.
    /// </summary>
    [Fact]
    public void ExtractToDirectory_APakOver200MB_IsExtracted()
    {
        var zipPath = Path.Combine(Path.GetTempPath(), $"IcarusStarlink.Tests.{Guid.NewGuid():N}.zip");
        var destDir = CreateTempDirectory();
        const long size = 210_000_000;
        try
        {
            using (var archive = new System.IO.Compression.ZipArchive(File.Create(zipPath), System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("ZZ_Helicopter_P.pak", System.IO.Compression.CompressionLevel.Fastest);
                using var stream = entry.Open();
                var chunk = new byte[1_000_000];
                for (long written = 0; written < size; written += chunk.Length)
                {
                    stream.Write(chunk, 0, (int)Math.Min(chunk.Length, size - written));
                }
            }

            AnyArchiveExtractor.ExtractToDirectory(zipPath, destDir);

            Assert.Equal(size, new FileInfo(Path.Combine(destDir, "ZZ_Helicopter_P.pak")).Length);
        }
        finally
        {
            File.Delete(zipPath);
            Directory.Delete(destDir, recursive: true);
        }
    }

    /// <summary>
    /// Regression: a download cut off midway reached the player as "Import failed: End of Central
    /// Directory record could not be found.", with no next step. It now says the zip may be damaged
    /// and to download it again.
    /// </summary>
    [Fact]
    public void ExtractToDirectory_CutOffZip_SaysItsDamaged()
    {
        var zipPath = Path.Combine(Path.GetTempPath(), $"IcarusStarlink.Tests.{Guid.NewGuid():N}.zip");
        var destDir = CreateTempDirectory();
        try
        {
            using (var archive = new System.IO.Compression.ZipArchive(File.Create(zipPath), System.IO.Compression.ZipArchiveMode.Create))
            {
                foreach (var name in new[] { "readme.txt", "Mods/A/main.lua", "Mods/A/enabled.txt" })
                {
                    using var s = archive.CreateEntry(name).Open();
                    s.Write("some content"u8);
                }
            }

            // The first local header stays whole (what the format sniff reads); the end-of-central-
            // directory record at the end is cut short, as in a download that stopped early.
            var bytes = File.ReadAllBytes(zipPath);
            File.WriteAllBytes(zipPath, bytes[..^10]);

            var ex = Assert.Throws<FormatException>(() => AnyArchiveExtractor.ExtractToDirectory(zipPath, destDir));
            Assert.Contains("Download it again", ex.Message);
            Assert.Contains(Path.GetFileName(zipPath), ex.Message);
        }
        finally
        {
            File.Delete(zipPath);
            Directory.Delete(destDir, recursive: true);
        }
    }
}
