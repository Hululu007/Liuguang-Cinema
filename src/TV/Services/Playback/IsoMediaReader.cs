using System.Buffers.Binary;
using System.Text;
using LibVLCSharp.Shared;

namespace TV.Services.Playback;

internal readonly record struct IsoExtent(long Offset, long Length);

internal sealed record IsoMediaEntry(string Path, IReadOnlyList<IsoExtent> Extents, long TotalLength, string DiscKind);

/// <summary>
/// Pure C# ISO 9660 &amp; UDF (1.02 / 2.50 / 2.60) disc-image reader.
/// Locates the main movie feature inside DVD (VIDEO_TS/VTS_*.VOB), Blu-ray (BDMV/STREAM/*.m2ts),
/// or data ISO images so both local files and HTTP/cloud range streams play smoothly with instant seeking
/// even without external DVD navigation plugins or Java BD-J runtimes.
/// </summary>
internal static class IsoMediaReader
{
    private const int SectorSize = 2048;
    private const int MaxDirectorySectors = 256;
    private const int MaxEntries = 4096;
    private static readonly string[] DirectVideoExtensions =
        [".m2ts", ".mts", ".ts", ".mkv", ".mp4", ".m4v", ".mov", ".avi", ".vob", ".mpg", ".mpeg", ".webm", ".flv", ".wmv"];

    internal static bool IsIsoPath(string? pathOrUrl)
    {
        if (string.IsNullOrWhiteSpace(pathOrUrl)) return false;
        var path = Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uri) ? uri.AbsolutePath : pathOrUrl;
        return path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase);
    }

    internal static IsoMediaEntry? InspectFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return InspectStream(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log($"ISO 镜像解析跳过: {ex.GetType().Name}");
            return null;
        }
    }

    internal static IsoMediaEntry? InspectStream(Stream stream)
    {
        if (!stream.CanRead || !stream.CanSeek || stream.Length < SectorSize * 17) return null;

        // 1. Prefer UDF first (Blu-ray UDF 2.50/2.60 and modern DVD UDF 1.02 support >4 GB files).
        var files = new List<(string Path, List<IsoExtent> Extents, long Size)>();
        try { ReadUdfFiles(stream, files); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentOutOfRangeException)
        {
            files.Clear();
        }

        // 2. Fallback to ISO 9660 (classic DVD VIDEO_TS and data ISO images).
        if (files.Count == 0)
        {
            try { ReadIso9660Files(stream, files); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentOutOfRangeException)
            {
                files.Clear();
            }
        }

        return SelectMainFeature(files, stream.Length);
    }

    internal static IsoMediaEntry? SelectMainFeature(List<(string Path, List<IsoExtent> Extents, long Size)> files, long imageLength)
    {
        if (files.Count == 0) return null;

        // Filter valid extents inside image bounds.
        var valid = files
            .Select(f => (
                Path: f.Path.Replace('\\', '/').TrimStart('/'),
                Extents: f.Extents.Where(e => e.Offset >= 0 && e.Length > 0 && e.Offset + e.Length <= imageLength).ToList(),
                f.Size))
            .Where(f => f.Extents.Count > 0 && f.Size > 0)
            .ToList();
        if (valid.Count == 0) return null;

        // Priority 1: Blu-ray BDMV/STREAM/*.m2ts (pick largest stream = main movie feature).
        var blurayStreams = valid
            .Where(f => f.Path.Contains("BDMV/STREAM/", StringComparison.OrdinalIgnoreCase) &&
                        f.Path.EndsWith(".m2ts", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.Size)
            .ToList();
        if (blurayStreams.Count > 0)
        {
            var main = blurayStreams[0];
            return new IsoMediaEntry(main.Path, main.Extents, main.Extents.Sum(e => e.Length), "Blu-ray");
        }

        // Priority 2: DVD VIDEO_TS/VTS_XX_1..9.VOB (group by title set VTS_XX_, skip _0.VOB menu, concatenate parts in order).
        var dvdTitles = valid
            .Where(f => f.Path.Contains("VIDEO_TS/", StringComparison.OrdinalIgnoreCase) &&
                        f.Path.EndsWith(".vob", StringComparison.OrdinalIgnoreCase))
            .Select(f => (File: f, Name: Path.GetFileName(f.Path).ToUpperInvariant()))
            .Where(x => x.Name.StartsWith("VTS_", StringComparison.Ordinal) && x.Name.Length >= 12 &&
                        x.Name[4] is >= '0' and <= '9' && x.Name[5] is >= '0' and <= '9' && x.Name[6] == '_' &&
                        x.Name[7] is >= '1' and <= '9')
            .GroupBy(x => x.Name[..6], StringComparer.Ordinal)
            .Select(group =>
            {
                var ordered = group.OrderBy(x => x.Name, StringComparer.Ordinal).ToList();
                var extents = ordered.SelectMany(x => x.File.Extents).ToList();
                return (TitleSet: group.Key, Extents: extents, Total: extents.Sum(e => e.Length), FirstPath: ordered[0].File.Path);
            })
            .OrderByDescending(g => g.Total)
            .ToList();
        if (dvdTitles.Count > 0)
        {
            var main = dvdTitles[0];
            return new IsoMediaEntry(main.FirstPath, main.Extents, main.Total, "DVD");
        }

        // Priority 3: Largest standalone video file anywhere inside the ISO image.
        var directVideo = valid
            .Where(f => DirectVideoExtensions.Contains(Path.GetExtension(f.Path), StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(f => f.Size)
            .FirstOrDefault();
        if (directVideo.Extents is { Count: > 0 })
            return new IsoMediaEntry(directVideo.Path, directVideo.Extents, directVideo.Extents.Sum(e => e.Length), "ISO");

        return null;
    }

    // ==================== ISO 9660 Reader ====================
    private static void ReadIso9660Files(Stream stream, List<(string Path, List<IsoExtent> Extents, long Size)> output)
    {
        var sector = new byte[SectorSize];
        var foundPvd = false;
        var isJoliet = false;
        uint rootLba = 0, rootLen = 0;

        for (var s = 16; s < 32; s++)
        {
            if (!ReadSector(stream, s, sector)) break;
            if (sector[1] != (byte)'C' || sector[2] != (byte)'D' || sector[3] != (byte)'0' ||
                sector[4] != (byte)'0' || sector[5] != (byte)'1') break;
            var type = sector[0];
            if (type == 255) break;
            if (type == 1 && !foundPvd)
            {
                foundPvd = true;
                rootLba = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 2, 4));
                rootLen = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 10, 4));
            }
            else if (type == 2 && sector[88] == 0x25 && sector[89] == 0x2F && sector[90] is 0x40 or 0x43 or 0x45)
            {
                // Prefer Joliet SVD when present for full Unicode names, while still reading valid extents.
                isJoliet = true;
                rootLba = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 2, 4));
                rootLen = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 10, 4));
            }
        }
        if (!foundPvd && !isJoliet || rootLba == 0 || rootLen == 0) return;

        var multiExtent = new Dictionary<string, (List<IsoExtent> Extents, long Size)>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Prefix, uint Lba, uint Length)>();
        var visited = new HashSet<uint>();
        queue.Enqueue(("", rootLba, Math.Min(rootLen, (uint)(MaxDirectorySectors * SectorSize))));

        while (queue.Count > 0 && output.Count + multiExtent.Count < MaxEntries)
        {
            var (prefix, lba, length) = queue.Dequeue();
            if (!visited.Add(lba) || length == 0) continue;
            var clampedLen = (int)Math.Min(length, MaxDirectorySectors * SectorSize);
            var dirBytes = new byte[clampedLen];
            if (!ReadAt(stream, (long)lba * SectorSize, dirBytes)) continue;

            var pos = 0;
            while (pos < dirBytes.Length)
            {
                var recLen = dirBytes[pos];
                if (recLen == 0)
                {
                    // Skip to next 2048-byte sector boundary.
                    pos = ((pos / SectorSize) + 1) * SectorSize;
                    continue;
                }
                if (pos + recLen > dirBytes.Length || recLen < 34) break;
                var extentLba = BinaryPrimitives.ReadUInt32LittleEndian(dirBytes.AsSpan(pos + 2, 4));
                var dataLen = BinaryPrimitives.ReadUInt32LittleEndian(dirBytes.AsSpan(pos + 10, 4));
                var flags = dirBytes[pos + 25];
                var nameLen = dirBytes[pos + 32];
                if (33 + nameLen <= recLen && nameLen > 0)
                {
                    var nameSpan = dirBytes.AsSpan(pos + 33, nameLen);
                    if (!(nameLen == 1 && (nameSpan[0] == 0 || nameSpan[0] == 1)))
                    {
                        var name = isJoliet
                            ? Encoding.BigEndianUnicode.GetString(nameSpan)
                            : Encoding.Latin1.GetString(nameSpan);
                        var semi = name.IndexOf(';');
                        if (semi >= 0) name = name[..semi];
                        name = name.TrimEnd('.');
                        if (name.Length > 0)
                        {
                            var full = prefix.Length == 0 ? name : $"{prefix}/{name}";
                            var isDir = (flags & 0x02) != 0;
                            if (isDir)
                            {
                                queue.Enqueue((full, extentLba, dataLen));
                            }
                            else if (dataLen > 0)
                            {
                                var ext = new IsoExtent((long)extentLba * SectorSize, dataLen);
                                if (!multiExtent.TryGetValue(full, out var entry))
                                    multiExtent[full] = ([ext], dataLen);
                                else
                                {
                                    entry.Extents.Add(ext);
                                    multiExtent[full] = (entry.Extents, entry.Size + dataLen);
                                }
                            }
                        }
                    }
                }
                pos += recLen;
            }
        }

        foreach (var (path, value) in multiExtent)
            output.Add((path, value.Extents, value.Size));
    }

    // ==================== UDF (ECMA-167 / Blu-ray 2.50 & DVD 1.02) Reader ====================
    private sealed class UdfPartitionContext
    {
        internal uint PartitionStartSector;
        internal uint PartitionLength;
        internal uint BlockSize = SectorSize;
        internal bool HasMetadataPartition;
        internal uint MetadataPartitionNumber = 1;
        internal List<IsoExtent> MetadataFileExtents = [];

        internal bool ReadLogicalBlock(Stream stream, uint logicalBlock, ushort partitionRef, byte[] buffer)
        {
            if (HasMetadataPartition && partitionRef == MetadataPartitionNumber && MetadataFileExtents.Count > 0)
            {
                var targetOffset = (long)logicalBlock * BlockSize;
                long cursor = 0;
                foreach (var ext in MetadataFileExtents)
                {
                    if (targetOffset < cursor + ext.Length)
                    {
                        var physOffset = ext.Offset + (targetOffset - cursor);
                        return ReadAt(stream, physOffset, buffer);
                    }
                    cursor += ext.Length;
                }
                return false;
            }
            var physicalSector = (long)PartitionStartSector + logicalBlock;
            return ReadAt(stream, physicalSector * BlockSize, buffer);
        }
    }

    private static void ReadUdfFiles(Stream stream, List<(string Path, List<IsoExtent> Extents, long Size)> output)
    {
        var sector = new byte[SectorSize];
        // Anchor Volume Descriptor Pointer (AVDP) at sector 256, lastSector - 256, or lastSector.
        if (!ReadSector(stream, 256, sector) || ReadUdfTagId(sector) != 2)
        {
            var lastSector = stream.Length / SectorSize - 1;
            var foundAtTail = lastSector > 512 && ReadSector(stream, lastSector - 256, sector) && ReadUdfTagId(sector) == 2;
            if (!foundAtTail && (lastSector <= 256 || !ReadSector(stream, lastSector, sector) || ReadUdfTagId(sector) != 2))
                return;
        }

        var vdsLen = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(16, 4));
        var vdsLoc = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(20, 4));
        if (vdsLen < SectorSize || vdsLoc == 0) return;

        var ctx = new UdfPartitionContext();
        uint fsdBlock = 0;
        ushort fsdPart = 0;
        uint metadataFileBlock = 0;
        ushort metadataPartRef = 0;
        var vdsSectors = (int)Math.Min(vdsLen / SectorSize, 64);

        for (var i = 0; i < vdsSectors; i++)
        {
            if (!ReadSector(stream, vdsLoc + i, sector)) break;
            var tagId = ReadUdfTagId(sector);
            if (tagId == 8) break; // Terminating Descriptor
            if (tagId == 5) // Partition Descriptor
            {
                ctx.PartitionStartSector = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(188, 4));
                ctx.PartitionLength = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(192, 4));
            }
            else if (tagId == 6) // Logical Volume Descriptor
            {
                var blockSize = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(212, 4));
                if (blockSize is >= 512 and <= 65536) ctx.BlockSize = blockSize;
                // LogicalVolumeContentsUse (long_ad at offset 248): len(4), loc.block(4), loc.part(2)
                fsdBlock = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(248 + 4, 4));
                fsdPart = BinaryPrimitives.ReadUInt16LittleEndian(sector.AsSpan(248 + 8, 2));
                var mapTableLen = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(264, 4));
                var numMaps = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(268, 4));
                // Parse Partition Maps starting at offset 440 to detect UDF 2.50+ Metadata Partition (Type 2).
                var mpPos = 440;
                for (uint m = 0; m < numMaps && mpPos + 2 < SectorSize && mpPos - 440 < mapTableLen; m++)
                {
                    var mapType = sector[mpPos];
                    var mapLen = sector[mpPos + 1];
                    if (mapLen < 2 || mpPos + mapLen > SectorSize) break;
                    if (mapType == 2 && mapLen >= 64)
                    {
                        var typeId = Encoding.ASCII.GetString(sector, mpPos + 5, 23).TrimEnd('\0');
                        if (typeId.Contains("UDF Metadata Partition", StringComparison.Ordinal))
                        {
                            ctx.HasMetadataPartition = true;
                            ctx.MetadataPartitionNumber = m;
                            metadataPartRef = BinaryPrimitives.ReadUInt16LittleEndian(sector.AsSpan(mpPos + 38, 2));
                            metadataFileBlock = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(mpPos + 40, 4));
                        }
                    }
                    mpPos += mapLen;
                }
            }
        }

        if (ctx.PartitionStartSector == 0) return;
        var blockBuf = new byte[ctx.BlockSize];

        // Resolve UDF 2.50 Metadata File physical extents if present (standard for all Blu-ray ISOs!).
        if (ctx.HasMetadataPartition)
        {
            if (!ctx.ReadLogicalBlock(stream, metadataFileBlock, metadataPartRef, blockBuf)) return;
            var metaExtents = ReadUdfFileExtents(stream, ctx, blockBuf, metadataPartRef, out _, out _);
            if (metaExtents.Count == 0) return;
            ctx.MetadataFileExtents = metaExtents;
        }

        // Read File Set Descriptor (Tag 256)
        if (!ctx.ReadLogicalBlock(stream, fsdBlock, fsdPart, blockBuf) || ReadUdfTagId(blockBuf) != 256) return;
        // Root Directory ICB (long_ad at offset 400): len(4), loc.block(4), loc.part(2)
        var rootBlock = BinaryPrimitives.ReadUInt32LittleEndian(blockBuf.AsSpan(400 + 4, 4));
        var rootPart = BinaryPrimitives.ReadUInt16LittleEndian(blockBuf.AsSpan(400 + 8, 2));

        var queue = new Queue<(string Prefix, uint Block, ushort Part)>();
        var visited = new HashSet<(uint, ushort)>();
        queue.Enqueue(("", rootBlock, rootPart));

        while (queue.Count > 0 && output.Count < MaxEntries)
        {
            var (prefix, icbBlock, icbPart) = queue.Dequeue();
            if (!visited.Add((icbBlock, icbPart))) continue;
            if (!ctx.ReadLogicalBlock(stream, icbBlock, icbPart, blockBuf)) continue;
            var feTag = ReadUdfTagId(blockBuf);
            if (feTag is not (261 or 266)) continue;

            var dirBytes = ReadUdfDirectoryData(stream, ctx, blockBuf, icbPart);
            if (dirBytes.Length == 0) continue;

            var pos = 0;
            while (pos + 38 <= dirBytes.Length)
            {
                if (ReadUdfTagId(dirBytes.AsSpan(pos)) != 257) break; // File Identifier Descriptor
                var chars = dirBytes[pos + 18];
                var fileIdLen = dirBytes[pos + 19];
                var childBlock = BinaryPrimitives.ReadUInt32LittleEndian(dirBytes.AsSpan(pos + 20 + 4, 4));
                var childPart = BinaryPrimitives.ReadUInt16LittleEndian(dirBytes.AsSpan(pos + 20 + 8, 2));
                var implLen = BinaryPrimitives.ReadUInt16LittleEndian(dirBytes.AsSpan(pos + 36, 2));
                var nameStart = pos + 38 + implLen;
                if (nameStart + fileIdLen > dirBytes.Length) break;

                var isDeleted = (chars & 0x04) != 0;
                var isParent = (chars & 0x08) != 0;
                var isDir = (chars & 0x02) != 0;
                if (!isDeleted && !isParent && fileIdLen > 0)
                {
                    var name = DecodeUdfDString(dirBytes.AsSpan(nameStart, fileIdLen));
                    if (name.Length > 0)
                    {
                        var full = prefix.Length == 0 ? name : $"{prefix}/{name}";
                        if (isDir)
                        {
                            queue.Enqueue((full, childBlock, childPart));
                        }
                        else if (DirectVideoExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
                        {
                            var fileBuf = new byte[ctx.BlockSize];
                            if (ctx.ReadLogicalBlock(stream, childBlock, childPart, fileBuf) &&
                                ReadUdfTagId(fileBuf) is 261 or 266)
                            {
                                var extents = ReadUdfFileExtents(stream, ctx, fileBuf, childPart, out var infoLen, out _);
                                if (extents.Count > 0 && infoLen > 0)
                                    output.Add((full, extents, infoLen));
                            }
                        }
                    }
                }
                var totalLen = 38 + implLen + fileIdLen;
                pos += (totalLen + 3) & ~3;
            }
        }
    }

    private static byte[] ReadUdfDirectoryData(Stream stream, UdfPartitionContext ctx, ReadOnlySpan<byte> fe, ushort icbPart)
    {
        var extents = ReadUdfFileExtents(stream, ctx, fe, icbPart, out var infoLen, out var inlineData);
        if (inlineData.Length > 0) return inlineData;
        if (extents.Count == 0 || infoLen <= 0) return [];
        var toRead = (int)Math.Min(infoLen, MaxDirectorySectors * SectorSize);
        var result = new byte[toRead];
        var written = 0;
        foreach (var ext in extents)
        {
            if (written >= toRead) break;
            var chunk = (int)Math.Min(ext.Length, toRead - written);
            if (!ReadAt(stream, ext.Offset, result.AsSpan(written, chunk))) break;
            written += chunk;
        }
        return written == toRead ? result : result[..written];
    }

    private static List<IsoExtent> ReadUdfFileExtents(Stream stream, UdfPartitionContext ctx, ReadOnlySpan<byte> fe,
        ushort icbPart, out long infoLength, out byte[] inlineData)
    {
        infoLength = 0;
        inlineData = [];
        var tagId = ReadUdfTagId(fe);
        var isExtended = tagId == 266;
        if (!isExtended && tagId != 261) return [];
        var headerLen = isExtended ? 216 : 176;
        if (fe.Length < headerLen) return [];

        var icbFlags = BinaryPrimitives.ReadUInt16LittleEndian(fe.Slice(16 + 18, 2));
        var adType = icbFlags & 0x07; // 0 = short_ad (8B), 1 = long_ad (16B), 2 = ext_ad (20B), 3 = inline
        var rawInfoLength = BinaryPrimitives.ReadUInt64LittleEndian(fe.Slice(56, 8));
        if (rawInfoLength > long.MaxValue) return [];
        infoLength = (long)rawInfoLength;
        var eaLength = BinaryPrimitives.ReadUInt32LittleEndian(fe.Slice(isExtended ? 208 : 168, 4));
        var adLength = BinaryPrimitives.ReadUInt32LittleEndian(fe.Slice(isExtended ? 212 : 172, 4));
        if (eaLength > (uint)(fe.Length - headerLen)) return [];
        var adStart = headerLen + (int)eaLength;
        if (adLength == 0 || adLength > (uint)(fe.Length - adStart)) return [];
        var adLen = (int)adLength;

        var adSpan = fe.Slice(adStart, adLen);
        if (adType == 3)
        {
            inlineData = adSpan.ToArray();
            return [];
        }

        var extents = new List<IsoExtent>();
        var stride = adType switch { 0 => 8, 1 => 16, 2 => 20, _ => 0 };
        if (stride == 0) return extents;
        AppendUdfAllocationDescriptors(stream, ctx, adSpan, adType, icbPart, extents, maxContinuationHops: 64);
        if (infoLength > 0 && extents.Count > 0)
        {
            long remaining = infoLength;
            var trimmed = new List<IsoExtent>(extents.Count);
            foreach (var ext in extents)
            {
                if (remaining <= 0) break;
                var take = Math.Min(ext.Length, remaining);
                if (take > 0) trimmed.Add(new IsoExtent(ext.Offset, take));
                remaining -= take;
            }
            return trimmed;
        }
        return extents;
    }

    private static void AppendUdfAllocationDescriptors(Stream stream, UdfPartitionContext ctx, ReadOnlySpan<byte> adSpan,
        int adType, ushort icbPart, List<IsoExtent> extents, int maxContinuationHops)
    {
        var stride = adType switch { 0 => 8, 1 => 16, 2 => 20, _ => 0 };
        if (stride == 0) return;

        for (var i = 0; i + stride <= adSpan.Length; i += stride)
        {
            var rawLen = BinaryPrimitives.ReadUInt32LittleEndian(adSpan.Slice(i, 4));
            var extType = rawLen >> 30;
            var len = rawLen & 0x3FFFFFFF;
            if (len == 0) break;
            uint block;
            ushort part = icbPart;
            if (adType == 0)
            {
                block = BinaryPrimitives.ReadUInt32LittleEndian(adSpan.Slice(i + 4, 4));
            }
            else if (adType == 1)
            {
                block = BinaryPrimitives.ReadUInt32LittleEndian(adSpan.Slice(i + 4, 4));
                part = BinaryPrimitives.ReadUInt16LittleEndian(adSpan.Slice(i + 8, 2));
            }
            else
            {
                block = BinaryPrimitives.ReadUInt32LittleEndian(adSpan.Slice(i + 12, 4));
                part = BinaryPrimitives.ReadUInt16LittleEndian(adSpan.Slice(i + 16, 2));
            }

            if (extType == 3)
            {
                // UDF Allocation Extent Descriptor (Tag 258): continuation chain for fragmented >4 GB streams.
                if (maxContinuationHops <= 0 || len < 24 || len > 1024 * 1024) break;
                var aedBuf = new byte[Math.Max((int)len, ctx.BlockSize)];
                if (!ctx.ReadLogicalBlock(stream, block, part, aedBuf)) break;
                if (ReadUdfTagId(aedBuf) != 258) break;
                var aedLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(aedBuf.AsSpan(20, 4));
                if (aedLen <= 0 || aedLen > aedBuf.Length - 24) break;
                AppendUdfAllocationDescriptors(stream, ctx, aedBuf.AsSpan(24, aedLen), adType, icbPart, extents, maxContinuationHops - 1);
                break;
            }

            if (extType != 0) continue; // Only recorded & allocated extents

            if (ctx.HasMetadataPartition && part == ctx.MetadataPartitionNumber && ctx.MetadataFileExtents.Count > 0)
            {
                // Map logical metadata block to physical extent(s) inside the metadata file.
                var target = (long)block * ctx.BlockSize;
                long remaining = len;
                long cursor = 0;
                foreach (var metaExt in ctx.MetadataFileExtents)
                {
                    if (remaining <= 0) break;
                    if (target < cursor + metaExt.Length)
                    {
                        var offsetInMeta = Math.Max(0, target - cursor);
                        var take = Math.Min(remaining, metaExt.Length - offsetInMeta);
                        extents.Add(new IsoExtent(metaExt.Offset + offsetInMeta, take));
                        target += take;
                        remaining -= take;
                    }
                    cursor += metaExt.Length;
                }
            }
            else
            {
                extents.Add(new IsoExtent(((long)ctx.PartitionStartSector + block) * ctx.BlockSize, len));
            }
        }
    }

    private static ushort ReadUdfTagId(ReadOnlySpan<byte> data) =>
        data.Length >= 16 ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0, 2)) : (ushort)0;

    private static string DecodeUdfDString(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2) return string.Empty;
        return bytes[0] switch
        {
            8 => Encoding.Latin1.GetString(bytes[1..]).TrimEnd('\0'),
            16 => Encoding.BigEndianUnicode.GetString(bytes.Slice(1, (bytes.Length - 1) & ~1)).TrimEnd('\0'),
            _ => string.Empty
        };
    }

    private static bool ReadSector(Stream stream, long sectorIndex, byte[] buffer) =>
        ReadAt(stream, sectorIndex * SectorSize, buffer);

    private static bool ReadAt(Stream stream, long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset + buffer.Length > stream.Length) return false;
        stream.Position = offset;
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer[total..]);
            if (n <= 0) return false;
            total += n;
        }
        return true;
    }
}

/// <summary>
/// Seekable LibVLC MediaInput presenting one or more byte extents inside a local or HTTP-ranged ISO image
/// (e.g. a Blu-ray M2TS stream or concatenated DVD VTS title VOBs) with zero temporary copies.
/// </summary>
internal sealed class IsoExtentMediaInput : MediaInput
{
    private readonly object _sync = new();
    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private readonly IReadOnlyList<IsoExtent> _extents;
    private readonly long _totalLength;
    private long _position;
    private bool _disposed;

    internal IsoExtentMediaInput(string filePath, IsoMediaEntry entry)
        : this(new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            128 * 1024, FileOptions.RandomAccess), entry, ownsStream: true)
    { }

    internal IsoExtentMediaInput(Stream backingStream, IsoMediaEntry entry, bool ownsStream = true)
    {
        _stream = backingStream;
        _ownsStream = ownsStream;
        _extents = entry.Extents;
        _totalLength = entry.TotalLength;
        CanSeek = true;
    }

    public override bool Open(out ulong size)
    {
        lock (_sync)
        {
            size = (ulong)Math.Max(0, _totalLength);
            _position = 0;
            return !_disposed;
        }
    }

    public override int Read(nint buf, uint len)
    {
        lock (_sync)
        {
            if (_disposed || _position >= _totalLength || len == 0) return 0;
            var remaining = (int)Math.Min(len, _totalLength - _position);
            var written = 0;
            try
            {
                unsafe
                {
                    var destination = new Span<byte>((void*)buf, remaining);
                    long cursor = 0;
                    foreach (var extent in _extents)
                    {
                        if (written >= remaining) break;
                        var extentEnd = cursor + extent.Length;
                        if (_position < extentEnd)
                        {
                            var offsetInExtent = _position - cursor;
                            var toRead = (int)Math.Min(remaining - written, extent.Length - offsetInExtent);
                            _stream.Position = extent.Offset + offsetInExtent;
                            var n = _stream.Read(destination.Slice(written, toRead));
                            if (n <= 0) break;
                            written += n;
                            _position += n;
                        }
                        cursor = extentEnd;
                    }
                }
                return written;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException)
            {
                Diagnostics.Log($"ISO 数据读取中止: {ex.GetType().Name}");
                return written > 0 ? written : -1;
            }
        }
    }

    public override bool Seek(ulong offset)
    {
        lock (_sync)
        {
            if (_disposed || offset > (ulong)_totalLength) return false;
            _position = (long)offset;
            return true;
        }
    }

    public override void Close() { }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _ownsStream && _stream is HttpRangeIsoStream httpStream)
            httpStream.CancelPending();
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (disposing && _ownsStream) _stream.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Lightweight seekable read-only stream over an HTTP/loopback URL supporting byte-range requests,
/// enabling direct Blu-ray/DVD ISO playback from cloud drives and AList/WebDAV without downloading the full image.
/// </summary>
internal sealed class HttpRangeIsoStream : Stream
{
    private const int ChunkSize = 2 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly Uri _uri;
    private readonly IReadOnlyDictionary<string, string> _headers;
    private readonly long _length;
    private readonly CancellationTokenSource _lifetime = new();
    private byte[] _cache = [];
    private long _cacheStart = -1;
    private int _cacheLength;
    private long _position;
    private bool _disposed;

    internal void CancelPending()
    {
        try { _lifetime.Cancel(); } catch (ObjectDisposedException) { }
    }

    private HttpRangeIsoStream(HttpClient http, Uri uri, IReadOnlyDictionary<string, string> headers, long length)
    {
        _http = http;
        _uri = uri;
        _headers = headers;
        _length = length;
    }

    internal static async Task<HttpRangeIsoStream?> TryOpenAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken token)
    {
        if (uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0) return null;
        var http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        try
        {
            var currentUri = uri;
            var currentHeaders = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
            HttpResponseMessage? res = null;
            for (var hop = 0; hop < 5; hop++)
            {
                using var req = CreateRequest(currentUri, currentHeaders, 0, 1);
                res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if ((int)res.StatusCode is 301 or 302 or 303 or 307 or 308 && res.Headers.Location is { } loc &&
                    Uri.TryCreate(currentUri, loc, out var next) && next.Scheme is "http" or "https" && next.UserInfo.Length == 0 &&
                    !(currentUri.Scheme == "https" && next.Scheme == "http"))
                {
                    res.Dispose();
                    res = null;
                    currentHeaders = new Dictionary<string, string>(TV.Services.Http.MediaRequestHeaders.ForTarget(currentHeaders, uri, next), StringComparer.OrdinalIgnoreCase);
                    currentUri = next;
                    continue;
                }
                break;
            }
            using (res)
            {
                if (res is null || res.StatusCode != System.Net.HttpStatusCode.PartialContent ||
                    res.Content.Headers.ContentRange?.Length is not { } totalLength || totalLength < 2048 * 17)
                {
                    http.Dispose();
                    return null;
                }
                return new HttpRangeIsoStream(http, currentUri, currentHeaders, totalLength);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            http.Dispose();
            return null;
        }
    }

    private static HttpRequestMessage CreateRequest(Uri uri, IReadOnlyDictionary<string, string> headers, long from, long to)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, to);
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        return req;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position
    {
        get => _position;
        set => _position = Math.Clamp(value, 0, _length);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_disposed || _position >= _length || buffer.Length == 0) return 0;
        if (_cacheStart < 0 || _position < _cacheStart || _position >= _cacheStart + _cacheLength)
        {
            var fetchStart = _position;
            var fetchEnd = fetchStart + Math.Min(_length - fetchStart, Math.Max(ChunkSize, buffer.Length)) - 1;
            try
            {
                using var res = OpenRange(fetchStart, fetchEnd);
                if (res.StatusCode != System.Net.HttpStatusCode.PartialContent ||
                    res.Content.Headers.ContentRange is not { Unit: "bytes", From: var from } || from != fetchStart)
                    throw new IOException($"HTTP ISO 分段响应无效 ({(int)res.StatusCode})。");
                var expected = (int)(fetchEnd - fetchStart + 1);
                if (res.Content.Headers.ContentLength is { } cl && cl > expected + 4096)
                    throw new IOException("HTTP ISO 分段响应超过请求范围。");
                using var body = res.Content.ReadAsStream(_lifetime.Token);
                using var cancelReg = _lifetime.Token.Register(() => { try { res.Dispose(); } catch { } });
                if (_cache.Length < expected) _cache = new byte[Math.Max(expected, ChunkSize)];
                var filled = 0;
                while (filled < expected)
                {
                    _lifetime.Token.ThrowIfCancellationRequested();
                    var n = body.Read(_cache, filled, expected - filled);
                    if (n == 0) break;
                    filled += n;
                }
                if (filled == 0) throw new IOException("HTTP ISO 分段响应为空。");
                _cacheStart = fetchStart;
                _cacheLength = filled;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException)
            {
                throw new IOException("HTTP ISO 分段读取失败。", ex);
            }
        }
        var cacheOffset = (int)(_position - _cacheStart);
        var available = Math.Min(buffer.Length, _cacheLength - cacheOffset);
        if (available <= 0) return 0;
        _cache.AsSpan(cacheOffset, available).CopyTo(buffer);
        _position += available;
        return available;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var basePosition = origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => _position,
            SeekOrigin.End => _length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        long target;
        try { target = checked(basePosition + offset); }
        catch (OverflowException) { target = offset > 0 ? _length : 0; }
        _position = Math.Clamp(target, 0, _length);
        return _position;
    }

    private HttpResponseMessage OpenRange(long from, long to)
    {
        var target = _uri;
        for (var hop = 0; ; hop++)
        {
            using var request = CreateRequest(target, TV.Services.Http.MediaRequestHeaders.ForTarget(_headers, _uri, target), from, to);
            var response = _http.Send(request, HttpCompletionOption.ResponseHeadersRead, _lifetime.Token);
            if (!TV.Services.Http.MediaRequestHeaders.IsRedirect(response.StatusCode)) return response;
            using (response)
            {
                if (hop >= 5 || response.Headers.Location is not { } location || !Uri.TryCreate(target, location, out var next) ||
                    next.Scheme is not ("http" or "https") || next.UserInfo.Length > 0 || target.Scheme == "https" && next.Scheme == "http")
                    throw new IOException("HTTP ISO 重定向无效或超过限制。");
                target = next;
            }
        }
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;
        CancelPending();
        if (disposing)
        {
            _http.Dispose();
            _lifetime.Dispose();
            _cache = [];
        }
        base.Dispose(disposing);
    }
}
