using System.Buffers.Binary;

namespace VimmBridge;

/// <summary>
/// Works out how big a download will be from its first bytes, so progress can be shown as a
/// percentage even when the browser (not VimmBridge) is doing the download.
///   .7z  : the 32-byte start header gives the exact total size.
///   .zip : the first entry's header gives its compressed size (close to the total for
///          Vimm's one-file archives).
/// Returns 0 when it can't tell.
/// </summary>
public static class ArchiveProbe
{
    public static long TryGetTotalSize(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[1024];
            int n = fs.Read(head, 0, head.Length);
            return FromHeader(head.AsSpan(0, n));
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    public static long FromHeader(ReadOnlySpan<byte> h)
    {
        // 7z: 37 7A BC AF 27 1C | ver(2) | crc(4) | NextHeaderOffset(8) | NextHeaderSize(8) | crc(4)
        if (h.Length >= 32 && h[0] == 0x37 && h[1] == 0x7A && h[2] == 0xBC && h[3] == 0xAF && h[4] == 0x27 && h[5] == 0x1C)
        {
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(h[12..]);
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(h[20..]);
            if (offset == 0 || size == 0 || offset > (ulong)long.MaxValue / 2) return 0;
            return 32 + (long)offset + (long)size;
        }

        // zip local file header: 50 4B 03 04
        if (h.Length >= 30 && h[0] == 0x50 && h[1] == 0x4B && h[2] == 0x03 && h[3] == 0x04)
        {
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]);
            if ((flags & 0x0008) != 0) return 0;                     // sizes only known at the end
            long compressed = BinaryPrimitives.ReadUInt32LittleEndian(h[18..]);
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(h[26..]);
            int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(h[28..]);
            if (h.Length < 30 + nameLen + extraLen) return 0;

            if (compressed == 0xFFFFFFFF)                             // zip64: real sizes are in the extra field
            {
                compressed = 0;
                var extra = h.Slice(30 + nameLen, extraLen);
                for (int i = 0; i + 4 <= extra.Length;)
                {
                    ushort id = BinaryPrimitives.ReadUInt16LittleEndian(extra[i..]);
                    ushort len = BinaryPrimitives.ReadUInt16LittleEndian(extra[(i + 2)..]);
                    if (id == 0x0001 && len >= 16 && i + 4 + 16 <= extra.Length)
                    {
                        compressed = (long)BinaryPrimitives.ReadUInt64LittleEndian(extra[(i + 12)..]);
                        break;
                    }
                    i += 4 + len;
                }
                if (compressed == 0) return 0;
            }
            // local header + data + a small central directory at the end
            return 30 + nameLen + extraLen + compressed + 46 + nameLen + 22 + 32;
        }
        return 0;
    }
}
