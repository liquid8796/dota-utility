using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DotaUtility.App.Services;

public sealed class DotaMinimapIconProvider
{
    private const byte VtexFormatDxt5 = 2;
    private const byte VtexFormatBgra8888 = 28;
    private static readonly byte[] IconsDirectorySignature =
        Encoding.ASCII.GetBytes("panorama/images/heroes/icons\0");
    private static readonly byte[] ItemsDirectorySignature =
        Encoding.ASCII.GetBytes("panorama/images/items\0");
    private static readonly byte[] YCoCgSignature =
        Encoding.ASCII.GetBytes("YCoCg");

    private static readonly string[] CandidatePakDirectories =
    [
        @"D:\Program Files (x86)\Steam\steamapps\common\dota 2 beta\game\dota",
        @"C:\Program Files (x86)\Steam\steamapps\common\dota 2 beta\game\dota",
        @"E:\Program Files (x86)\Steam\steamapps\common\dota 2 beta\game\dota",
        @"D:\SteamLibrary\steamapps\common\dota 2 beta\game\dota",
        @"C:\SteamLibrary\steamapps\common\dota 2 beta\game\dota",
        @"E:\SteamLibrary\steamapps\common\dota 2 beta\game\dota",
    ];

    private readonly object _gate = new();
    private readonly Dictionary<string, VpkIconEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImageSource?> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private string? _dotaPakDirectory;
    private bool _indexLoaded;

    public DotaMinimapIconProvider(string? dotaPakDirectory = null)
    {
        _dotaPakDirectory = dotaPakDirectory;
    }

    public int LoadedEntryCount
    {
        get
        {
            lock (_gate)
            {
                EnsureIndexLoaded(processId: null);
                return _entries.Count;
            }
        }
    }

    public bool TryGetHeroIcon(string? heroName, int? processId, out ImageSource? icon)
    {
        icon = null;
        if (string.IsNullOrWhiteSpace(heroName))
        {
            return false;
        }

        var normalized = NormalizeHeroKey(heroName);
        lock (_gate)
        {
            EnsureIndexLoaded(processId);
            if (_iconCache.TryGetValue(normalized, out icon))
            {
                return icon is not null;
            }

            if (!_entries.TryGetValue(normalized, out var entry)
                && !_entries.TryGetValue($"npc_dota_hero_{normalized}", out entry))
            {
                _iconCache[normalized] = null;
                return false;
            }

            icon = LoadBitmapFromArchive(entry);
            _iconCache[normalized] = icon;
            return icon is not null;
        }
    }

    public bool TryGetWardShopIcon(bool isSentry, int? processId, out ImageSource? icon)
    {
        var key = isSentry ? "ward_sentry" : "ward_observer";
        lock (_gate)
        {
            EnsureIndexLoaded(processId);
            if (_iconCache.TryGetValue(key, out icon) && icon is not null)
            {
                return true;
            }

            if (_entries.TryGetValue(key, out var entry))
            {
                icon = LoadBitmapFromArchive(entry);
            }

            icon ??= CreateFallbackWardShopIcon(isSentry);
            _iconCache[key] = icon;
            return icon is not null;
        }
    }

    private void EnsureIndexLoaded(int? processId)
    {
        if (_indexLoaded)
        {
            return;
        }

        var pakDir = ResolveDotaPakDirectory(processId);
        if (string.IsNullOrWhiteSpace(pakDir))
        {
            return;
        }

        var dirVpkPath = Path.Combine(pakDir, "pak01_dir.vpk");
        if (!File.Exists(dirVpkPath))
        {
            return;
        }

        try
        {
            var bytes = File.ReadAllBytes(dirVpkPath);
            IndexVpkDirectory(bytes, IconsDirectorySignature);
            IndexVpkDirectory(bytes, ItemsDirectorySignature);

            _dotaPakDirectory = pakDir;
            _indexLoaded = _entries.Count > 0;
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void IndexVpkDirectory(byte[] bytes, ReadOnlySpan<byte> directorySignature)
    {
        var dirOffset = bytes.AsSpan().IndexOf(directorySignature);
        if (dirOffset < 0)
        {
            return;
        }

        var pos = dirOffset + directorySignature.Length;
        while (pos < bytes.Length)
        {
            var nameStart = pos;
            while (pos < bytes.Length && bytes[pos] != 0)
            {
                pos++;
            }

            if (pos >= bytes.Length)
            {
                break;
            }

            var nameLen = pos - nameStart;
            pos++; // skip '\0'
            if (nameLen == 0)
            {
                break;
            }

            if (pos + 18 > bytes.Length)
            {
                break;
            }

            var fileName = Encoding.ASCII.GetString(bytes, nameStart, nameLen);
            var preloadBytes = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(pos + 4, 2));
            var archiveIndex = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(pos + 6, 2));
            var entryOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 8, 4));
            var entryLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 12, 4));
            pos += 18 + preloadBytes;

            var itemKey = fileName.EndsWith("_png", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^4]
                : fileName;

            var entry = new VpkIconEntry(archiveIndex, entryOffset, entryLength);
            _entries[itemKey] = entry;

            const string Prefix = "npc_dota_hero_";
            if (itemKey.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                && itemKey.Length > Prefix.Length)
            {
                var shortKey = itemKey[Prefix.Length..];
                _entries.TryAdd(shortKey, entry);
            }
        }
    }

    private ImageSource? LoadBitmapFromArchive(VpkIconEntry entry)
    {
        if (string.IsNullOrWhiteSpace(_dotaPakDirectory) || entry.Length < 64 || entry.Length > 262_144)
        {
            return null;
        }

        var archivePath = Path.Combine(_dotaPakDirectory, $"pak01_{entry.ArchiveIndex:D3}.vpk");
        if (!File.Exists(archivePath))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (entry.Offset + entry.Length > stream.Length)
            {
                return null;
            }

            stream.Position = entry.Offset;
            var vtex = new byte[entry.Length];
            var totalRead = 0;
            while (totalRead < vtex.Length)
            {
                var read = stream.Read(vtex, totalRead, vtex.Length - totalRead);
                if (read <= 0)
                {
                    return null;
                }

                totalRead += read;
            }

            var nonStreamingSize = BinaryPrimitives.ReadInt32LittleEndian(vtex.AsSpan(0, 4));
            var dataRelOffset = BinaryPrimitives.ReadInt32LittleEndian(vtex.AsSpan(0x20, 4));
            var dataOffset = 0x20 + dataRelOffset;
            if (nonStreamingSize <= 0
                || nonStreamingSize >= vtex.Length
                || dataOffset < 0
                || dataOffset + 0x1C > vtex.Length)
            {
                return null;
            }

            var width = BinaryPrimitives.ReadUInt16LittleEndian(vtex.AsSpan(dataOffset + 0x14, 2));
            var height = BinaryPrimitives.ReadUInt16LittleEndian(vtex.AsSpan(dataOffset + 0x16, 2));
            var format = vtex[dataOffset + 0x1A];
            var stride = width * 4;
            var pixelByteCount = stride * height;

            if (width is 0 or > 256 || height is 0 or > 256)
            {
                return null;
            }

            byte[] pixelBytes;
            if (format == VtexFormatBgra8888)
            {
                if (nonStreamingSize + pixelByteCount > vtex.Length)
                {
                    return null;
                }

                pixelBytes = new byte[pixelByteCount];
                Buffer.BlockCopy(vtex, nonStreamingSize, pixelBytes, 0, pixelByteCount);
            }
            else if (format == VtexFormatDxt5)
            {
                var blocksWide = (width + 3) / 4;
                var blocksHigh = (height + 3) / 4;
                var dxtByteCount = blocksWide * blocksHigh * 16;
                if (nonStreamingSize + dxtByteCount > vtex.Length)
                {
                    return null;
                }

                var isYCoCg = vtex.AsSpan(0, nonStreamingSize).IndexOf(YCoCgSignature) >= 0;
                // Extract the largest (last) mipmap level at the end of the VTEX payload.
                var mipOffset = vtex.Length - dxtByteCount;
                if (mipOffset < nonStreamingSize)
                {
                    mipOffset = nonStreamingSize;
                }

                pixelBytes = DecodeDxt5ToBgra32(
                    vtex.AsSpan(mipOffset, dxtByteCount),
                    width,
                    height,
                    isYCoCg);
            }
            else
            {
                return null;
            }

            var bitmap = BitmapSource.Create(
                width,
                height,
                96d,
                96d,
                PixelFormats.Bgra32,
                palette: null,
                pixelBytes,
                stride);
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static byte[] DecodeDxt5ToBgra32(
        ReadOnlySpan<byte> dxtBytes,
        int width,
        int height,
        bool isYCoCg)
    {
        var output = new byte[width * height * 4];
        var blocksWide = (width + 3) / 4;
        var blocksHigh = (height + 3) / 4;
        Span<byte> alphas = stackalloc byte[8];
        Span<byte> rPal = stackalloc byte[4];
        Span<byte> gPal = stackalloc byte[4];
        Span<byte> bPal = stackalloc byte[4];

        var blockOffset = 0;
        for (var by = 0; by < blocksHigh; by++)
        {
            for (var bx = 0; bx < blocksWide; bx++)
            {
                var block = dxtBytes.Slice(blockOffset, 16);
                blockOffset += 16;

                var a0 = block[0];
                var a1 = block[1];
                alphas[0] = a0;
                alphas[1] = a1;
                if (a0 > a1)
                {
                    alphas[2] = (byte)(((6 * a0) + (1 * a1)) / 7);
                    alphas[3] = (byte)(((5 * a0) + (2 * a1)) / 7);
                    alphas[4] = (byte)(((4 * a0) + (3 * a1)) / 7);
                    alphas[5] = (byte)(((3 * a0) + (4 * a1)) / 7);
                    alphas[6] = (byte)(((2 * a0) + (5 * a1)) / 7);
                    alphas[7] = (byte)(((1 * a0) + (6 * a1)) / 7);
                }
                else
                {
                    alphas[2] = (byte)(((4 * a0) + (1 * a1)) / 5);
                    alphas[3] = (byte)(((3 * a0) + (2 * a1)) / 5);
                    alphas[4] = (byte)(((2 * a0) + (3 * a1)) / 5);
                    alphas[5] = (byte)(((1 * a0) + (4 * a1)) / 5);
                    alphas[6] = 0;
                    alphas[7] = 255;
                }

                ulong alphaBits =
                    block[2]
                    | ((ulong)block[3] << 8)
                    | ((ulong)block[4] << 16)
                    | ((ulong)block[5] << 24)
                    | ((ulong)block[6] << 32)
                    | ((ulong)block[7] << 40);

                var c0 = BinaryPrimitives.ReadUInt16LittleEndian(block.Slice(8, 2));
                var c1 = BinaryPrimitives.ReadUInt16LittleEndian(block.Slice(10, 2));
                var colorBits = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(12, 4));

                rPal[0] = (byte)((((c0 >> 11) & 0x1F) * 255) / 31);
                gPal[0] = (byte)((((c0 >> 5) & 0x3F) * 255) / 63);
                bPal[0] = (byte)(((c0 & 0x1F) * 255) / 31);

                rPal[1] = (byte)((((c1 >> 11) & 0x1F) * 255) / 31);
                gPal[1] = (byte)((((c1 >> 5) & 0x3F) * 255) / 63);
                bPal[1] = (byte)(((c1 & 0x1F) * 255) / 31);

                rPal[2] = (byte)(((2 * rPal[0]) + rPal[1]) / 3);
                gPal[2] = (byte)(((2 * gPal[0]) + gPal[1]) / 3);
                bPal[2] = (byte)(((2 * bPal[0]) + bPal[1]) / 3);

                rPal[3] = (byte)((rPal[0] + (2 * rPal[1])) / 3);
                gPal[3] = (byte)((gPal[0] + (2 * gPal[1])) / 3);
                bPal[3] = (byte)((bPal[0] + (2 * bPal[1])) / 3);

                for (var py = 0; py < 4; py++)
                {
                    var y = (by * 4) + py;
                    if (y >= height)
                    {
                        continue;
                    }

                    for (var px = 0; px < 4; px++)
                    {
                        var x = (bx * 4) + px;
                        if (x >= width)
                        {
                            continue;
                        }

                        var pixelIdx = (py * 4) + px;
                        var aIdx = (int)((alphaBits >> (pixelIdx * 3)) & 0x07);
                        var cIdx = (int)((colorBits >> (pixelIdx * 2)) & 0x03);

                        int r = rPal[cIdx];
                        int g = gPal[cIdx];
                        int b = bPal[cIdx];
                        int a = alphas[aIdx];

                        if (isYCoCg)
                        {
                            var scale = (b >> 3) + 1;
                            var co = (r - 128) / scale;
                            var cg = (g - 128) / scale;
                            var luma = a;
                            r = Math.Clamp(luma + co - cg, 0, 255);
                            g = Math.Clamp(luma + cg, 0, 255);
                            b = Math.Clamp(luma - co - cg, 0, 255);
                            a = 255;
                        }

                        var dst = ((y * width) + x) * 4;
                        output[dst + 0] = (byte)b;
                        output[dst + 1] = (byte)g;
                        output[dst + 2] = (byte)r;
                        output[dst + 3] = (byte)a;
                    }
                }
            }
        }

        return output;
    }

    private static ImageSource CreateFallbackWardShopIcon(bool isSentry)
    {
        const int width = 88;
        const int height = 64;
        var pixels = new byte[width * height * 4];
        var primaryR = isSentry ? (byte)56 : (byte)255;
        var primaryG = isSentry ? (byte)196 : (byte)214;
        var primaryB = isSentry ? (byte)255 : (byte)64;

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var idx = ((y * width) + x) * 4;
                var dx = (x - 44f) / 28f;
                var dy = (y - 32f) / 18f;
                var distSq = (dx * dx) + (dy * dy);
                if (distSq <= 0.18f)
                {
                    pixels[idx + 0] = 255;
                    pixels[idx + 1] = 255;
                    pixels[idx + 2] = 255;
                    pixels[idx + 3] = 255;
                }
                else if (distSq <= 1.0f)
                {
                    pixels[idx + 0] = primaryB;
                    pixels[idx + 1] = primaryG;
                    pixels[idx + 2] = primaryR;
                    pixels[idx + 3] = 255;
                }
                else
                {
                    pixels[idx + 0] = (byte)(isSentry ? 36 : 16);
                    pixels[idx + 1] = 24;
                    pixels[idx + 2] = (byte)(isSentry ? 14 : 38);
                    pixels[idx + 3] = 240;
                }
            }
        }

        var bmp = BitmapSource.Create(width, height, 96d, 96d, PixelFormats.Bgra32, null, pixels, width * 4);
        bmp.Freeze();
        return bmp;
    }

    private string? ResolveDotaPakDirectory(int? processId)
    {
        if (!string.IsNullOrWhiteSpace(_dotaPakDirectory)
            && File.Exists(Path.Combine(_dotaPakDirectory, "pak01_dir.vpk")))
        {
            return _dotaPakDirectory;
        }

        if (processId is int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                var exePath = process.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    var gameDir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(exePath)!, "..", ".."));
                    var candidate = Path.Combine(gameDir, "dota");
                    if (File.Exists(Path.Combine(candidate, "pak01_dir.vpk")))
                    {
                        return candidate;
                    }
                }
            }
            catch
            {
            }
        }

        foreach (var candidate in CandidatePakDirectories)
        {
            if (File.Exists(Path.Combine(candidate, "pak01_dir.vpk")))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string NormalizeHeroKey(string heroName)
    {
        var trimmed = heroName.Trim();
        if (trimmed.EndsWith("_png", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        return trimmed;
    }

    private readonly record struct VpkIconEntry(ushort ArchiveIndex, uint Offset, uint Length);
}
