using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalMediaManager.Bridge;

internal sealed record IsoExtent(long ByteOffset, long Length);

internal sealed record IsoFeatureDescriptor(
    string Kind,
    string VirtualExtension,
    string DisplayName,
    long TotalLength,
    IReadOnlyList<IsoExtent> Extents);

/// <summary>
/// Zero-extraction read-only parser for non-encrypted DVD/BD/data ISO disc images.
/// Locates the main feature (largest VIDEO_TS title set VTS_XX_1..9.VOB, largest BDMV/STREAM .m2ts,
/// or largest video file) in milliseconds via ISO-9660 or UDF (ECMA-167) directory tables.
/// </summary>
internal static partial class IsoDiscStreamExtractor
{
    private const int DefaultSectorSize = 2048;
    private const int MaxDirectoryDepth = 12;
    private const int MaxEntries = 8192;

    [GeneratedRegex(@"^VTS_(?<set>\d{2})_(?<part>[1-9])\.VOB$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DvdTitleVobRegex();

    private static readonly HashSet<string> GenericVideoExtensions = new(StringComparer.OrdinalIgnoreCase) {
        ".m2ts", ".ts", ".vob", ".mpg", ".mpeg", ".mp4", ".mkv", ".avi", ".mov", ".m4v",
        ".wmv", ".flv", ".webm", ".rmvb", ".rm", ".asf", ".3gp",
    };

    private sealed record DiscFileEntry(string FullPath, string Name, long Length, IReadOnlyList<IsoExtent> Extents);

    public static IsoFeatureDescriptor? TryExtractMainFeature(string isoPath)
    {
        if (string.IsNullOrWhiteSpace(isoPath) || !File.Exists(isoPath)) return null;
        try {
            using var stream = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < 18 * DefaultSectorSize) return null;

            // UDF first (covers almost all DVD-Video and Blu-ray BD-Video ISO images),
            // then fall back to ISO-9660.
            List<DiscFileEntry> files = TryParseUdf(stream);
            if (files.Count == 0)
                files = TryParseIso9660(stream);
            if (files.Count == 0)
                return null;

            return SelectMainFeature(files);
        } catch {
            return null;
        }
    }

    private static IsoFeatureDescriptor? SelectMainFeature(List<DiscFileEntry> files)
    {
        // 1. DVD-Video: VIDEO_TS/VTS_XX_1.VOB..VTS_XX_9.VOB (skip VTS_XX_0.VOB menus and VIDEO_TS.VOB)
        var dvdGroups = new Dictionary<string, List<(int Part, DiscFileEntry Entry)>>(StringComparer.OrdinalIgnoreCase);
        foreach (DiscFileEntry file in files) {
            if (file.Length <= 0 || file.Extents.Count == 0) continue;
            string normPath = file.FullPath.Replace('\\', '/').TrimStart('/');
            if (!normPath.StartsWith("VIDEO_TS/", StringComparison.OrdinalIgnoreCase)
                && !normPath.Contains("/VIDEO_TS/", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            Match m = DvdTitleVobRegex().Match(file.Name);
            if (!m.Success) continue;
            string setKey = m.Groups["set"].Value;
            int part = int.Parse(m.Groups["part"].Value, CultureInfo.InvariantCulture);
            if (!dvdGroups.TryGetValue(setKey, out var list)) {
                list = [];
                dvdGroups[setKey] = list;
            }
            list.Add((part, file));
        }
        if (dvdGroups.Count > 0) {
            var bestSet = dvdGroups
                .Select(kv => new {
                    Set = kv.Key,
                    Parts = kv.Value.OrderBy(p => p.Part).ToList(),
                    Total = kv.Value.Sum(p => p.Entry.Length),
                })
                .OrderByDescending(x => x.Total)
                .First();
            var extents = new List<IsoExtent>();
            foreach (var part in bestSet.Parts) extents.AddRange(part.Entry.Extents);
            if (extents.Count > 0 && bestSet.Total > 0) {
                return new IsoFeatureDescriptor("dvd", ".vob", $"VTS_{bestSet.Set} ({bestSet.Parts.Count} VOB)", bestSet.Total, MergeAdjacentExtents(extents));
            }
        }

        // 2. Blu-ray BD-Video: largest .m2ts under BDMV/STREAM
        DiscFileEntry? bestBd = files
            .Where(f => f.Length > 0 && f.Extents.Count > 0
                && f.Name.EndsWith(".m2ts", StringComparison.OrdinalIgnoreCase)
                && f.FullPath.Replace('\\', '/').Contains("BDMV/STREAM/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.Length)
            .FirstOrDefault();
        if (bestBd is not null) {
            return new IsoFeatureDescriptor("bluray", ".m2ts", bestBd.Name, bestBd.Length, MergeAdjacentExtents(bestBd.Extents));
        }

        // 3. Fallback: largest generic video file anywhere on the disc
        DiscFileEntry? largestVideo = files
            .Where(f => f.Length > 0 && f.Extents.Count > 0
                && GenericVideoExtensions.Contains(Path.GetExtension(f.Name)))
            .OrderByDescending(f => f.Length)
            .FirstOrDefault();
        if (largestVideo is not null) {
            string ext = Path.GetExtension(largestVideo.Name).ToLowerInvariant();
            return new IsoFeatureDescriptor("data-video", ext, largestVideo.Name, largestVideo.Length, MergeAdjacentExtents(largestVideo.Extents));
        }

        return null;
    }

    private static IReadOnlyList<IsoExtent> MergeAdjacentExtents(IReadOnlyList<IsoExtent> source)
    {
        if (source.Count <= 1) return source;
        var merged = new List<IsoExtent>(source.Count) { source[0] };
        for (int i = 1; i < source.Count; i++) {
            IsoExtent prev = merged[^1];
            IsoExtent curr = source[i];
            if (curr.Length <= 0) continue;
            if (prev.ByteOffset + prev.Length == curr.ByteOffset) {
                merged[^1] = new IsoExtent(prev.ByteOffset, prev.Length + curr.Length);
            } else {
                merged.Add(curr);
            }
        }
        return merged;
    }

    // -------------------------------------------------------------------------
    // ISO-9660 + Joliet (SVD) parser
    // -------------------------------------------------------------------------
    private static List<DiscFileEntry> TryParseIso9660(FileStream stream)
    {
        var files = new List<DiscFileEntry>();
        byte[] sector = new byte[DefaultSectorSize];

        // Scan volume descriptors starting at sector 16 for PVD (type 1) and Joliet SVD (type 2)
        uint pvdRootLba = 0, pvdRootLen = 0;
        uint jolietRootLba = 0, jolietRootLen = 0;
        int blockSize = DefaultSectorSize;
        int jolietBlockSize = DefaultSectorSize;
        bool foundPvd = false;
        bool foundJoliet = false;
        for (int s = 16; s < 32; s++) {
            long pos = (long)s * DefaultSectorSize;
            if (pos + DefaultSectorSize > stream.Length) break;
            if (!ReadExact(stream, pos, sector, 0, DefaultSectorSize)) break;
            if (sector[1] != (byte)'C' || sector[2] != (byte)'D' || sector[3] != (byte)'0' || sector[4] != (byte)'0' || sector[5] != (byte)'1')
                break;
            byte descType = sector[0];
            if (descType == 255) break;
            if (descType == 1) {
                int logicalBlock = BinaryPrimitives.ReadUInt16LittleEndian(sector.AsSpan(128, 2));
                if (logicalBlock is >= 512 and <= 8192) blockSize = logicalBlock;
                pvdRootLba = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 2, 4));
                pvdRootLen = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 10, 4));
                foundPvd = pvdRootLba > 0 && pvdRootLen > 0;
            } else if (descType == 2) {
                string esc = Encoding.ASCII.GetString(sector, 88, 32).TrimEnd('\0');
                if (esc.StartsWith("%/@", StringComparison.Ordinal)
                    || esc.StartsWith("%/C", StringComparison.Ordinal)
                    || esc.StartsWith("%/E", StringComparison.Ordinal)) {
                    int logicalBlock = BinaryPrimitives.ReadUInt16LittleEndian(sector.AsSpan(128, 2));
                    if (logicalBlock is >= 512 and <= 8192) jolietBlockSize = logicalBlock;
                    jolietRootLba = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 2, 4));
                    jolietRootLen = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 10, 4));
                    foundJoliet = jolietRootLba > 0 && jolietRootLen > 0;
                }
            }
        }
        if (foundJoliet) {
            var visitedJoliet = new HashSet<long>();
            WalkIso9660Directory(stream, jolietBlockSize, (long)jolietRootLba * jolietBlockSize, jolietRootLen, "", 0, visitedJoliet, files, joliet: true);
            if (files.Count > 0) return files;
        }
        if (!foundPvd) return files;

        var visitedDirs = new HashSet<long>();
        WalkIso9660Directory(stream, blockSize, (long)pvdRootLba * blockSize, pvdRootLen, "", 0, visitedDirs, files, joliet: false);
        return files;
    }

    private static void WalkIso9660Directory(
        FileStream stream, int blockSize, long dirOffset, long dirLength,
        string prefix, int depth, HashSet<long> visitedDirs, List<DiscFileEntry> files, bool joliet)
    {
        if (depth > MaxDirectoryDepth || files.Count >= MaxEntries || dirLength <= 0 || dirLength > 8L * 1024 * 1024)
            return;
        if (!visitedDirs.Add(dirOffset)) return;
        if (dirOffset < 0 || dirOffset + dirLength > stream.Length) return;

        byte[] buf = new byte[dirLength];
        if (!ReadExact(stream, dirOffset, buf, 0, buf.Length)) return;

        int pos = 0;
        List<IsoExtent>? pendingMultiExtents = null;
        string? pendingMultiPath = null;
        string? pendingMultiName = null;
        long pendingMultiLen = 0;

        while (pos < buf.Length && files.Count < MaxEntries) {
            byte recLen = buf[pos];
            if (recLen == 0) {
                int nextBlock = ((pos / blockSize) + 1) * blockSize;
                if (nextBlock <= pos || nextBlock >= buf.Length) break;
                pos = nextBlock;
                continue;
            }
            if (pos + recLen > buf.Length || recLen < 34) break;

            uint extentLba = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos + 2, 4));
            uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos + 10, 4));
            byte flags = buf[pos + 25];
            byte nameLen = buf[pos + 32];
            if (33 + nameLen <= recLen && nameLen > 0) {
                bool isSpecial = nameLen == 1 && (buf[pos + 33] == 0 || buf[pos + 33] == 1);
                if (!isSpecial) {
                    string rawName = joliet && (nameLen & 1) == 0
                        ? Encoding.BigEndianUnicode.GetString(buf, pos + 33, nameLen)
                        : Encoding.Latin1.GetString(buf, pos + 33, nameLen);
                    int semi = rawName.IndexOf(';');
                    if (semi >= 0) rawName = rawName[..semi];
                    rawName = rawName.TrimEnd('.').Trim();
                    if (rawName.Length > 0) {
                        bool isDir = (flags & 0x02) != 0;
                        bool hasMoreExtents = (flags & 0x80) != 0;
                        string fullPath = string.IsNullOrEmpty(prefix) ? rawName : $"{prefix}/{rawName}";
                        long byteOffset = (long)extentLba * blockSize;
                        if (isDir) {
                            WalkIso9660Directory(stream, blockSize, byteOffset, dataLen, fullPath, depth + 1, visitedDirs, files, joliet);
                        } else if (dataLen > 0 && byteOffset >= 0 && byteOffset + dataLen <= stream.Length) {
                            if (hasMoreExtents) {
                                if (pendingMultiExtents is null || !string.Equals(pendingMultiPath, fullPath, StringComparison.OrdinalIgnoreCase)) {
                                    pendingMultiExtents = [];
                                    pendingMultiPath = fullPath;
                                    pendingMultiName = rawName;
                                    pendingMultiLen = 0;
                                }
                                pendingMultiExtents.Add(new IsoExtent(byteOffset, dataLen));
                                pendingMultiLen += dataLen;
                            } else if (pendingMultiExtents is not null && string.Equals(pendingMultiPath, fullPath, StringComparison.OrdinalIgnoreCase)) {
                                pendingMultiExtents.Add(new IsoExtent(byteOffset, dataLen));
                                pendingMultiLen += dataLen;
                                files.Add(new DiscFileEntry(fullPath, pendingMultiName ?? rawName, pendingMultiLen, pendingMultiExtents));
                                pendingMultiExtents = null;
                                pendingMultiPath = null;
                                pendingMultiName = null;
                                pendingMultiLen = 0;
                            } else {
                                pendingMultiExtents = null;
                                files.Add(new DiscFileEntry(fullPath, rawName, dataLen, [new IsoExtent(byteOffset, dataLen)]));
                            }
                        }
                    }
                }
            }
            pos += recLen;
        }
    }

    // -------------------------------------------------------------------------
    // UDF (ECMA-167 / UDF 1.02 / 2.01 / 2.50 Metadata Partition) parser
    // -------------------------------------------------------------------------
    private sealed record UdfPartitionContext(
        long PhysicalBaseByte,
        uint BlockSize,
        int MetadataPartitionRef,
        IReadOnlyList<IsoExtent>? MetadataExtents)
    {
        public bool TryReadBlock(FileStream stream, uint logicalBlock, int partitionRef, byte[] buffer)
        {
            if (partitionRef == MetadataPartitionRef && MetadataExtents is { Count: > 0 }) {
                long virtualByte = (long)logicalBlock * BlockSize;
                long cursor = 0;
                foreach (IsoExtent ext in MetadataExtents) {
                    if (virtualByte >= cursor && virtualByte + buffer.Length <= cursor + ext.Length) {
                        long physOffset = ext.ByteOffset + (virtualByte - cursor);
                        return ReadExact(stream, physOffset, buffer, 0, buffer.Length);
                    }
                    cursor += ext.Length;
                }
                return false;
            }
            long offset = PhysicalBaseByte + (long)logicalBlock * BlockSize;
            return ReadExact(stream, offset, buffer, 0, buffer.Length);
        }

        public long ResolvePhysicalByteOffset(uint logicalBlock, int partitionRef)
        {
            if (partitionRef == MetadataPartitionRef && MetadataExtents is { Count: > 0 }) {
                long virtualByte = (long)logicalBlock * BlockSize;
                long cursor = 0;
                foreach (IsoExtent ext in MetadataExtents) {
                    if (virtualByte >= cursor && virtualByte < cursor + ext.Length)
                        return ext.ByteOffset + (virtualByte - cursor);
                    cursor += ext.Length;
                }
                return -1;
            }
            return PhysicalBaseByte + (long)logicalBlock * BlockSize;
        }
    }

    private static List<DiscFileEntry> TryParseUdf(FileStream stream)
    {
        var files = new List<DiscFileEntry>();
        byte[] sector = new byte[DefaultSectorSize];

        // Anchor Volume Descriptor Pointer (Tag 2) at sector 256, N-256, N-1, or N-257
        long totalSectors = stream.Length / DefaultSectorSize;
        bool foundAvdp = false;
        foreach (long candidate in new[] { 256L, totalSectors - 256, totalSectors - 1, totalSectors - 257 }) {
            if (candidate < 0 || candidate >= totalSectors) continue;
            if (ReadExact(stream, candidate * DefaultSectorSize, sector, 0, DefaultSectorSize) && ReadUdfTagId(sector) == 2) {
                foundAvdp = true;
                break;
            }
        }
        if (!foundAvdp) return files;

        uint mainVdsLen = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(16, 4));
        uint mainVdsLoc = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(20, 4));
        if (mainVdsLen < DefaultSectorSize || mainVdsLoc == 0) return files;

        long partitionStartSector = -1;
        uint logicalBlockSize = DefaultSectorSize;
        uint fsdLen = 0;
        uint fsdBlock = 0;
        int fsdPartRef = 0;
        int metadataPartRef = -1;
        uint metadataFileLoc = 0;
        uint metadataMirrorLoc = 0;

        int vdsSectors = (int)Math.Min(mainVdsLen / DefaultSectorSize, 64);
        for (int i = 0; i < vdsSectors; i++) {
            long pos = (long)(mainVdsLoc + (uint)i) * DefaultSectorSize;
            if (!ReadExact(stream, pos, sector, 0, DefaultSectorSize)) break;
            ushort tag = ReadUdfTagId(sector);
            if (tag == 8) break; // Terminating Descriptor
            if (tag == 5) { // Partition Descriptor
                partitionStartSector = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(188, 4));
            } else if (tag == 6) { // Logical Volume Descriptor
                uint lbs = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(212, 4));
                if (lbs is >= 512 and <= 8192) logicalBlockSize = lbs;
                // LogicalVolumeContentsUse (16 bytes at offset 248) is a LongAD pointing to File Set Descriptor
                fsdLen = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(248, 4)) & 0x3FFF_FFFFu;
                fsdBlock = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(252, 4));
                fsdPartRef = BinaryPrimitives.ReadUInt16LittleEndian(sector.AsSpan(256, 2));

                // Parse LVD Partition Maps (ECMA-167 offset 440) for UDF 2.50/2.60 Blu-ray Metadata Partition
                uint mapTableLen = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(264, 4));
                uint mapCount = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(268, 4));
                int mapPos = 440;
                int mapEnd = Math.Min(sector.Length, 440 + (int)Math.Min(mapTableLen, 1024));
                for (int mapIdx = 0; mapIdx < mapCount && mapPos + 2 <= mapEnd; mapIdx++) {
                    byte mapType = sector[mapPos];
                    byte mapLen = sector[mapPos + 1];
                    if (mapLen < 2 || mapPos + mapLen > mapEnd) break;
                    if (mapType == 2 && mapLen >= 48) {
                        string ident = Encoding.ASCII.GetString(sector, mapPos + 4, 24);
                        if (ident.Contains("UDF Metadata Partition", StringComparison.OrdinalIgnoreCase)) {
                            metadataPartRef = mapIdx;
                            metadataFileLoc = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(mapPos + 40, 4));
                            metadataMirrorLoc = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(mapPos + 44, 4));
                        }
                    }
                    mapPos += mapLen;
                }
            }
        }

        if (partitionStartSector < 0 || fsdLen == 0) return files;
        long partitionBaseByte = partitionStartSector * logicalBlockSize;

        // If UDF 2.50+ Metadata Partition is present, read Metadata File Entry extents first
        IReadOnlyList<IsoExtent>? metadataExtents = null;
        var baseCtx = new UdfPartitionContext(partitionBaseByte, logicalBlockSize, -1, null);
        if (metadataPartRef >= 0) {
            if (TryReadUdfFileEntry(stream, baseCtx, metadataFileLoc, 0, out _, out _, out var metaExts, out _) && metaExts.Count > 0) {
                metadataExtents = metaExts;
            } else if (metadataMirrorLoc > 0 && TryReadUdfFileEntry(stream, baseCtx, metadataMirrorLoc, 0, out _, out _, out var mirrorExts, out _) && mirrorExts.Count > 0) {
                metadataExtents = mirrorExts;
            }
        }
        var udfCtx = new UdfPartitionContext(partitionBaseByte, logicalBlockSize, metadataPartRef, metadataExtents);

        // File Set Descriptor (Tag 256)
        byte[] fsdBuf = new byte[logicalBlockSize];
        if (!udfCtx.TryReadBlock(stream, fsdBlock, fsdPartRef, fsdBuf) || ReadUdfTagId(fsdBuf) != 256)
            return files;

        // RootDirectoryICB (LongAD at offset 400: len@400, block@404, partRef@408)
        uint rootIcbBlock = BinaryPrimitives.ReadUInt32LittleEndian(fsdBuf.AsSpan(404, 4));
        int rootIcbPartRef = BinaryPrimitives.ReadUInt16LittleEndian(fsdBuf.AsSpan(408, 2));
        var visitedIcbs = new HashSet<(int, uint)>();
        WalkUdfDirectory(stream, udfCtx, rootIcbBlock, rootIcbPartRef, "", 0, visitedIcbs, files);
        return files;
    }

    private static void WalkUdfDirectory(
        FileStream stream, UdfPartitionContext ctx, uint icbBlock, int icbPartRef,
        string prefix, int depth, HashSet<(int, uint)> visitedIcbs, List<DiscFileEntry> files)
    {
        if (depth > MaxDirectoryDepth || files.Count >= MaxEntries || !visitedIcbs.Add((icbPartRef, icbBlock)))
            return;

        if (!TryReadUdfFileEntry(stream, ctx, icbBlock, icbPartRef, out bool isDir, out long infoLen, out var extents, out byte[]? inlineData))
            return;
        if (!isDir || infoLen <= 0 || infoLen > 8L * 1024 * 1024) return;

        byte[]? dirBytes = inlineData ?? ReadExtentsIntoBuffer(stream, extents, infoLen);
        if (dirBytes is null || dirBytes.Length == 0) return;

        int pos = 0;
        while (pos + 38 <= dirBytes.Length && files.Count < MaxEntries) {
            if (ReadUdfTagId(dirBytes.AsSpan(pos)) != 257) break; // File Identifier Descriptor
            byte characteristics = dirBytes[pos + 18];
            byte fileIdLen = dirBytes[pos + 19];
            uint childIcbBlock = BinaryPrimitives.ReadUInt32LittleEndian(dirBytes.AsSpan(pos + 24, 4));
            int childIcbPartRef = BinaryPrimitives.ReadUInt16LittleEndian(dirBytes.AsSpan(pos + 28, 2));
            ushort implUseLen = BinaryPrimitives.ReadUInt16LittleEndian(dirBytes.AsSpan(pos + 36, 2));

            int nameStart = pos + 38 + implUseLen;
            int totalFidLen = 38 + implUseLen + fileIdLen;
            int paddedLen = ((totalFidLen + 3) / 4) * 4;
            if (paddedLen <= 0 || pos + paddedLen > dirBytes.Length) break;

            bool isParent = (characteristics & 0x08) != 0;
            bool isDeleted = (characteristics & 0x04) != 0;
            if (!isParent && !isDeleted && fileIdLen > 0 && nameStart + fileIdLen <= dirBytes.Length) {
                string name = DecodeUdfDString(dirBytes.AsSpan(nameStart, fileIdLen)).Trim();
                if (name.Length > 0) {
                    string fullPath = string.IsNullOrEmpty(prefix) ? name : $"{prefix}/{name}";
                    bool childIsDir = (characteristics & 0x02) != 0;
                    if (childIsDir) {
                        WalkUdfDirectory(stream, ctx, childIcbBlock, childIcbPartRef, fullPath, depth + 1, visitedIcbs, files);
                    } else if (TryReadUdfFileEntry(stream, ctx, childIcbBlock, childIcbPartRef, out _, out long fileLen, out var fileExtents, out _)
                        && fileLen > 0 && fileExtents.Count > 0) {
                        files.Add(new DiscFileEntry(fullPath, name, fileLen, fileExtents));
                    }
                }
            }
            pos += paddedLen;
        }
    }

    private static bool TryReadUdfFileEntry(
        FileStream stream, UdfPartitionContext ctx, uint icbBlock, int icbPartRef,
        out bool isDirectory, out long infoLength, out List<IsoExtent> extents, out byte[]? inlineData)
    {
        isDirectory = false;
        infoLength = 0;
        extents = [];
        inlineData = null;

        byte[] buf = new byte[ctx.BlockSize];
        if (!ctx.TryReadBlock(stream, icbBlock, icbPartRef, buf)) return false;

        ushort tag = ReadUdfTagId(buf);
        if (tag is not (261 or 266)) return false; // File Entry (261) or Extended File Entry (266)

        byte fileType = buf[16 + 11]; // ICBTag.FileType (4 = Directory, 5 = File, 250 = Metadata File)
        ushort icbFlags = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(16 + 18, 2));
        int adType = icbFlags & 0x07; // 0 = ShortAD, 1 = LongAD, 2 = ExtendedAD, 3 = Inline
        isDirectory = fileType == 4;

        infoLength = (long)BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(56, 8));
        int eaLenOffset = tag == 266 ? 208 : 168;
        int adLenOffset = tag == 266 ? 212 : 172;
        int baseAdOffset = tag == 266 ? 216 : 176;

        uint eaLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(eaLenOffset, 4));
        uint adLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(adLenOffset, 4));
        int adStart = baseAdOffset + (int)eaLen;
        if (adStart < 0 || adStart > buf.Length) return false;
        int adAvailable = (int)Math.Min(adLen, (uint)(buf.Length - adStart));

        if (adType == 3) {
            int copyLen = (int)Math.Min(adAvailable, Math.Max(0, infoLength));
            if (copyLen > 0) {
                inlineData = new byte[copyLen];
                Buffer.BlockCopy(buf, adStart, inlineData, 0, copyLen);
            }
            return true;
        }

        int stride = adType switch { 0 => 8, 1 => 16, 2 => 20, _ => 0 };
        if (stride == 0) return false;

        long remaining = infoLength;
        ReadUdfAllocationDescriptors(stream, ctx, buf, adStart, adAvailable, adType, stride, icbPartRef, ref remaining, extents, depth: 0);
        return true;
    }

    private static void ReadUdfAllocationDescriptors(
        FileStream stream, UdfPartitionContext ctx, byte[] buf, int adStart, int adAvailable,
        int adType, int stride, int defaultPartRef, ref long remaining, List<IsoExtent> extents, int depth)
    {
        if (depth > 8 || remaining <= 0) return;
        for (int p = adStart; p + stride <= adStart + adAvailable && remaining > 0; p += stride) {
            uint rawLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(p, 4));
            uint extentFlag = rawLen >> 30;
            uint len = rawLen & 0x3FFF_FFFFu;
            uint locBlock = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(p + 4, 4));
            int extPartRef = adType is 1 or 2
                ? BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(p + 8, 2))
                : defaultPartRef;
            if (len == 0) continue;
            if (extentFlag == 3) {
                // Continuation extent: Allocation Extent Descriptor (Tag 258)
                byte[] aedBuf = new byte[ctx.BlockSize];
                if (ctx.TryReadBlock(stream, locBlock, extPartRef, aedBuf) && ReadUdfTagId(aedBuf) == 258) {
                    uint aedLen = BinaryPrimitives.ReadUInt32LittleEndian(aedBuf.AsSpan(20, 4));
                    int aedAvail = (int)Math.Min(aedLen, (uint)(aedBuf.Length - 24));
                    ReadUdfAllocationDescriptors(stream, ctx, aedBuf, 24, aedAvail, adType, stride, extPartRef, ref remaining, extents, depth + 1);
                }
                continue;
            }
            long clampedLen = Math.Min(len, remaining);
            long extentByteOffset = ctx.ResolvePhysicalByteOffset(locBlock, extPartRef);
            if (extentByteOffset >= 0 && extentByteOffset + clampedLen <= stream.Length) {
                extents.Add(new IsoExtent(extentByteOffset, clampedLen));
                remaining -= clampedLen;
            }
        }
    }

    private static byte[]? ReadExtentsIntoBuffer(FileStream stream, IReadOnlyList<IsoExtent> extents, long totalLength)
    {
        if (totalLength <= 0 || totalLength > 8L * 1024 * 1024) return null;
        byte[] data = new byte[totalLength];
        int written = 0;
        foreach (IsoExtent ext in extents) {
            int toRead = (int)Math.Min(ext.Length, data.Length - written);
            if (toRead <= 0) break;
            if (!ReadExact(stream, ext.ByteOffset, data, written, toRead)) return null;
            written += toRead;
        }
        return data;
    }

    private static string DecodeUdfDString(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return string.Empty;
        byte compId = bytes[0];
        ReadOnlySpan<byte> payload = bytes[1..];
        if (compId == 8) return Encoding.Latin1.GetString(payload).TrimEnd('\0');
        if (compId == 16) return Encoding.BigEndianUnicode.GetString(payload).TrimEnd('\0');
        return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
    }

    private static ushort ReadUdfTagId(ReadOnlySpan<byte> sector) =>
        sector.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(sector[..2]) : (ushort)0;

    private static bool ReadExact(FileStream stream, long offset, byte[] buffer, int destOffset, int count)
    {
        if (offset < 0 || offset + count > stream.Length) return false;
        stream.Position = offset;
        int total = 0;
        while (total < count) {
            int read = stream.Read(buffer, destOffset + total, count - total);
            if (read <= 0) return false;
            total += read;
        }
        return true;
    }
}

/// <summary>
/// Loopback-only HTTP Range server exposing extracted ISO main-feature extents as a seekable virtual
/// media stream for local ffprobe/ffmpeg transcoding with zero disk extraction.
/// </summary>
internal sealed class IsoLoopbackRangeServer : IDisposable
{
    public static IsoLoopbackRangeServer Shared { get; } = new();

    private sealed record RegisteredFeature(string IsoPath, IsoFeatureDescriptor Feature, DateTimeOffset LastAccessUtc);

    private readonly object startGate = new();
    private readonly ConcurrentDictionary<string, RegisteredFeature> entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> pathKeyToToken = new(StringComparer.Ordinal);
    private TcpListener? listener;
    private int port;
    private CancellationTokenSource? cts;

    public string Register(string isoPath, IsoFeatureDescriptor feature)
    {
        EnsureStarted();
        PruneExpired();
        var fi = new FileInfo(isoPath);
        string pathKey = $"{Path.GetFullPath(isoPath)}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        if (pathKeyToToken.TryGetValue(pathKey, out string? existingToken) && entries.ContainsKey(existingToken)) {
            entries[existingToken] = new RegisteredFeature(Path.GetFullPath(isoPath), feature, DateTimeOffset.UtcNow);
            return BuildUrl(existingToken, feature.VirtualExtension);
        }

        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        entries[token] = new RegisteredFeature(Path.GetFullPath(isoPath), feature, DateTimeOffset.UtcNow);
        pathKeyToToken[pathKey] = token;
        return BuildUrl(token, feature.VirtualExtension);
    }

    private string BuildUrl(string token, string ext)
    {
        string cleanExt = string.IsNullOrWhiteSpace(ext) ? ".vob" : (ext.StartsWith('.') ? ext : "." + ext);
        return $"http://127.0.0.1:{port}/{token}/feature{cleanExt}";
    }

    private void EnsureStarted()
    {
        if (listener is not null) return;
        lock (startGate) {
            if (listener is not null) return;
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            cts = new CancellationTokenSource();
            listener = tcp;
            _ = Task.Run(() => AcceptLoopAsync(tcp, cts.Token));
        }
    }

    private void PruneExpired()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - TimeSpan.FromHours(6);
        foreach (var kv in entries) {
            if (kv.Value.LastAccessUtc < cutoff) entries.TryRemove(kv.Key, out _);
        }
    }

    private async Task AcceptLoopAsync(TcpListener tcp, CancellationToken token)
    {
        while (!token.IsCancellationRequested) {
            TcpClient client;
            try { client = await tcp.AcceptTcpClientAsync(token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { continue; }
            _ = Task.Run(() => HandleClientAsync(client, token), token);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client) {
            try {
                client.NoDelay = true;
                using NetworkStream net = client.GetStream();
                string? headerBlock = await ReadHeaderBlockAsync(net, token);
                if (string.IsNullOrEmpty(headerBlock)) return;

                string[] lines = headerBlock.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;
                string[] reqParts = lines[0].Split(' ');
                if (reqParts.Length < 2) return;
                string method = reqParts[0].ToUpperInvariant();
                if (method is not ("GET" or "HEAD")) {
                    await WriteStatusAsync(net, "405 Method Not Allowed", token);
                    return;
                }

                string rawTarget = reqParts[1].Split('?')[0];
                string[] segments = rawTarget.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length < 1 || !entries.TryGetValue(segments[0], out RegisteredFeature? entry)) {
                    await WriteStatusAsync(net, "404 Not Found", token);
                    return;
                }
                entries[segments[0]] = entry with { LastAccessUtc = DateTimeOffset.UtcNow };
                if (!File.Exists(entry.IsoPath)) {
                    await WriteStatusAsync(net, "404 Not Found", token);
                    return;
                }

                long total = entry.Feature.TotalLength;
                long start = 0;
                long end = total - 1;
                bool isPartial = false;

                foreach (string line in lines.Skip(1)) {
                    if (!line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) continue;
                    string rangeVal = line["Range:".Length..].Trim();
                    if (!rangeVal.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) continue;
                    string spec = rangeVal["bytes=".Length..].Split(',')[0].Trim();
                    string[] bounds = spec.Split('-');
                    if (bounds.Length == 2) {
                        if (string.IsNullOrEmpty(bounds[0]) && long.TryParse(bounds[1], out long suffixLen) && suffixLen > 0) {
                            start = Math.Max(0, total - suffixLen);
                            end = total - 1;
                            isPartial = true;
                        } else if (long.TryParse(bounds[0], out long s)) {
                            start = s;
                            end = !string.IsNullOrEmpty(bounds[1]) && long.TryParse(bounds[1], out long e)
                                ? Math.Min(e, total - 1)
                                : total - 1;
                            isPartial = true;
                        }
                    }
                }

                if (start < 0 || start >= total || end < start) {
                    string resp = $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{total}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    await net.WriteAsync(Encoding.ASCII.GetBytes(resp), token);
                    return;
                }

                long contentLength = end - start + 1;
                string statusLine = isPartial ? "HTTP/1.1 206 Partial Content" : "HTTP/1.1 200 OK";
                var sb = new StringBuilder();
                sb.Append(statusLine).Append("\r\n");
                sb.Append("Content-Type: video/mpeg\r\n");
                sb.Append("Accept-Ranges: bytes\r\n");
                sb.Append("Content-Length: ").Append(contentLength.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                if (isPartial)
                    sb.Append("Content-Range: bytes ").Append(start).Append('-').Append(end).Append('/').Append(total).Append("\r\n");
                sb.Append("Connection: close\r\n\r\n");
                await net.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), token);

                if (method == "HEAD") return;

                await StreamExtentsAsync(entry.IsoPath, entry.Feature.Extents, start, contentLength, net, token);
            } catch {
                // Client disconnected (common when ffmpeg seeks and closes HTTP connection)
            }
        }
    }

    private static async Task StreamExtentsAsync(
        string isoPath, IReadOnlyList<IsoExtent> extents, long logicalStart, long remaining,
        NetworkStream destination, CancellationToken token)
    {
        await using var file = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous);
        byte[] buffer = new byte[65536];
        long cursor = 0;

        foreach (IsoExtent extent in extents) {
            if (remaining <= 0) break;
            long extentEnd = cursor + extent.Length;
            if (logicalStart >= extentEnd) {
                cursor = extentEnd;
                continue;
            }
            long offsetInside = Math.Max(0, logicalStart - cursor);
            long available = extent.Length - offsetInside;
            long toCopy = Math.Min(available, remaining);
            file.Position = extent.ByteOffset + offsetInside;

            while (toCopy > 0) {
                int chunk = (int)Math.Min(buffer.Length, toCopy);
                int read = await file.ReadAsync(buffer.AsMemory(0, chunk), token);
                if (read <= 0) return;
                await destination.WriteAsync(buffer.AsMemory(0, read), token);
                toCopy -= read;
                remaining -= read;
            }
            cursor = extentEnd;
        }
    }

    private static async Task<string?> ReadHeaderBlockAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] buf = new byte[4096];
        int total = 0;
        while (total < buf.Length) {
            int read = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), token);
            if (read <= 0) break;
            total += read;
            string current = Encoding.ASCII.GetString(buf, 0, total);
            int idx = current.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (idx >= 0) return current[..idx];
        }
        return null;
    }

    private static Task WriteStatusAsync(NetworkStream net, string status, CancellationToken token) =>
        net.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token).AsTask();

    public void Dispose()
    {
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        cts?.Dispose();
    }
}
