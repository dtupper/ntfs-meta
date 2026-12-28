using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;
using static Mft;

delegate void RecordHandler(int index, Span<byte> record);

/// One parsed MFT file record. Base != 0 marks an extension record belonging to record Base.
/// Ext lists the extension records holding this record's names or $DATA (from a resident attribute list).
record struct MftRecord(bool InUse, bool Dir, int Base, bool HasList, string? Name, int Parent,
                        bool HasData, long Size, long Alloc, long Modified, long Accessed, long[]? Ext = null);

/// Read-only access to an NTFS volume: raw $MFT scan, single-record lookup, USN journal.
sealed class Volume
{
    const uint QueryJournalCode = 0x000900F4, ReadJournalCode = 0x000900BB, GetRecordCode = 0x00090068;

    public readonly string Drive;
    public readonly int RecordSize;
    public long RecordCount { get; private set; }
    readonly long cluster;
    List<(long Lcn, long Len)> runs = [];
    readonly SafeFileHandle h;
    SafeFileHandle? journal; // separate handle: blocking journal reads would serialize other I/O

    // Index.Load and then the single journal watcher own these synchronous I/O buffers.
    readonly byte[] recordInput = new byte[8], recordOutput;
    readonly byte[] journalInput = new byte[40], journalOutput = new byte[1 << 16];

    public Volume(string drive)
    {
        Drive = drive;
        h = Open();
        var boot = new byte[4096];
        if (RandomAccess.Read(h, boot, 0) != boot.Length) throw new IOException("Short read from NTFS boot sector");
        if (Encoding.ASCII.GetString(boot, 3, 4) != "NTFS") throw new InvalidOperationException($"{drive}: is not NTFS");

        int spc = boot[0x0D];
        int sector = U16(boot, 0x0B);
        int c = (sbyte)boot[0x40];
        if (sector is < 512 or > 4096 || (sector & (sector - 1)) != 0 || spc is > 128 and < 244 || c < -16)
            throw new InvalidOperationException($"{drive}: has an unsupported NTFS geometry");
        cluster = (long)sector * (spc <= 0x80 ? spc : 1 << (256 - spc));
        RecordSize = c > 0 ? checked((int)(c * cluster)) : 1 << -c;
        if (cluster <= 0 || (cluster & (cluster - 1)) != 0 || RecordSize is < 1024 or > 65536 || (RecordSize & (RecordSize - 1)) != 0)
            throw new InvalidOperationException($"{drive}: has an unsupported NTFS geometry");
        recordOutput = new byte[12 + RecordSize];
    }

    /// Re-reads where the $MFT lives and how big it is; it grows as files are created.
    public void Reload()
    {
        // Record 0 is $MFT itself; its $DATA runs tell us where every other record lives.
        var rec = ReadRecord(0) ?? throw new InvalidOperationException("Unreadable $MFT record");
        var (r, bytes) = Mft.MftDataRuns(rec);
        if (bytes < 6L * RecordSize || bytes % RecordSize != 0 || bytes / RecordSize > Array.MaxLength)
            throw new InvalidOperationException("Invalid or unsupported $MFT size");
        if (checked(r.Sum(x => x.Len) * cluster) < bytes) throw new InvalidOperationException("$MFT is too fragmented (needs an attribute list); not supported");
        (runs, RecordCount) = (r, bytes / RecordSize);
    }

    SafeFileHandle Open() => File.OpenHandle($@"\\.\{Drive}:", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

    /// Streams every MFT record straight off the disk in large sequential reads.
    public void Scan(RecordHandler f)
    {
        var buf = new byte[4 << 20];
        long idx = 0;
        int pending = 0;
        foreach (var (lcn, len) in runs)
        {
            if (idx == RecordCount) break;
            long bytes = Math.Min(checked(len * cluster), (RecordCount - idx) * RecordSize - pending);
            if (lcn < 0)
            {
                if (pending != 0 || bytes % RecordSize != 0) throw new IOException("Partial sparse $MFT record");
                idx += bytes / RecordSize;
                continue;
            }
            for (long pos = 0; pos < bytes;)
            {
                int want = (int)Math.Min(buf.Length - pending, bytes - pos);
                int n = RandomAccess.Read(h, buf.AsSpan(pending, want), checked(lcn * cluster + pos));
                if (n != want) throw new IOException("Short read from $MFT");
                pos += n;
                int end = pending + n, o = 0;
                for (; o + RecordSize <= end; o += RecordSize)
                {
                    var record = buf.AsSpan(o, RecordSize);
                    if (Mft.Fixup(record)) f((int)idx, record);
                    // A concurrent write can tear a raw read. Retry via NTFS, but skip unused slots.
                    else if ((record.StartsWith("FILE"u8) || record.StartsWith("BAAD"u8)) && ReadRecord(idx) is { } current)
                        f((int)idx, current);
                    idx++;
                }
                // With small clusters a record can straddle two noncontiguous runs.
                pending = end - o;
                if (pending != 0) buf.AsSpan(o, pending).CopyTo(buf);
            }
        }
        if (idx != RecordCount) throw new IOException("Incomplete $MFT run list");
    }

    /// Current record via the file system (cache-coherent, unlike raw reads). Null if not in use; throws on I/O errors.
    public byte[]? ReadRecord(long frn)
    {
        var o = recordOutput;
        WriteInt64LittleEndian(recordInput, frn);
        if (!DeviceIoControl(h, GetRecordCode, recordInput, recordInput.Length, o, o.Length, out int n, 0))
            return Marshal.GetLastWin32Error() is 2 or 87 ? null : throw new Win32Exception();
        if (n < o.Length || U32(o, 8) != RecordSize)
            throw new IOException("Incomplete NTFS file record");
        // NTFS returns the nearest in-use record at or below frn, so a mismatch means frn was deleted.
        if ((I64(o, 0) & M48) != frn) return null;
        var record = o.AsSpan(12, RecordSize);
        if (!Mft.Fixup(record, fromFileSystem: true)) throw new IOException($"Invalid NTFS file record {frn}");
        return record.ToArray();
    }

    public (long Id, long Next) QueryJournal()
    {
        var o = new byte[80];
        try
        {
            if (Ioctl(h, QueryJournalCode, null, o) < 24) throw new IOException("Incomplete USN journal header");
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1179) // ERROR_JOURNAL_NOT_ACTIVE
        {
            throw new IOException($"The USN journal is inactive on {Drive}:. Enable it with fsutil usn createjournal before starting.", e);
        }
        return (I64(o, 0), I64(o, 16));
    }

    /// Blocks until the journal has entries past usn; returns the record numbers that changed.
    public HashSet<long> ReadJournal(long id, ref long usn)
    {
        journal ??= Open();
        var i = journalInput;
        WriteInt64LittleEndian(i, usn);
        WriteUInt32LittleEndian(i.AsSpan(8), 0xFFFFFFFF); // all reasons
        WriteInt64LittleEndian(i.AsSpan(24), 1);          // wait for at least one byte
        WriteInt64LittleEndian(i.AsSpan(32), id);
        var o = journalOutput;
        int n = Ioctl(journal, ReadJournalCode, i, o);
        return ParseJournal(o.AsSpan(0, n), ref usn);
    }

    internal static HashSet<long> ParseJournal(ReadOnlySpan<byte> data, ref long usn)
    {
        if (data.Length < 8) throw new IOException("Incomplete USN journal response");
        var changed = new HashSet<long>();
        for (int p = 8; p < data.Length;)
        {
            // USN_RECORD_V2 has a 60-byte fixed prefix followed by the file name.
            if (data.Length - p < 60) throw new IOException("Incomplete USN record");
            uint len = U32(data, p);
            if (len < 60 || len > data.Length - p)
                throw new IOException("Invalid USN record length");
            if (U16(data, p + 4) != 2) throw new IOException("Unsupported USN record version");
            changed.Add(I64(data, p + 8) & M48);
            p += (int)len;
        }
        usn = I64(data, 0); // commit the cursor only after validating the entire batch
        return changed;
    }

    static int Ioctl(SafeFileHandle h, uint code, byte[]? i, byte[] o) =>
        DeviceIoControl(h, code, i, i?.Length ?? 0, o, o.Length, out int n, 0) ? n : throw new Win32Exception();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[]? inBuf, int inLen, byte[] outBuf, int outLen, out int returned, nint overlapped);

}

/// Parsing of raw MFT file records.
static class Mft
{
    internal const long M48 = 0xFFFF_FFFF_FFFF;
    const uint StandardInfo = 0x10, AttrList = 0x20, FileName = 0x30, Data = 0x80, End = 0xFFFFFFFF;

    /// Validates the FILE signature and undoes the update-sequence protection on each 512-byte stride.
    public static bool Fixup(Span<byte> r, bool fromFileSystem = false)
    {
        if (r.Length < 48 || U32(r, 0) != 0x454C4946) return false; // "FILE"
        int usa = U16(r, 4), n = U16(r, 6);
        if (r.Length % 512 != 0 || n != r.Length / 512 + 1 || usa < 0x2A || usa + 2 * n > 510) return false;
        // FSCTL_GET_NTFS_FILE_RECORD can supply already-restored data. Raw disk reads
        // must match every tag before we change any bytes, or the record is torn.
        ushort tag = U16(r, usa);
        for (int i = 1; i < n; i++)
            if (U16(r, i * 512 - 2) != tag) return fromFileSystem;
        for (int i = 1; i < n; i++)
            WriteUInt16LittleEndian(r[(i * 512 - 2)..], U16(r, usa + 2 * i));
        return true;
    }

    /// Parses a record already fixed up by Scan or ReadRecord.
    public static bool Parse(Span<byte> r, out MftRecord rec)
    {
        rec = default;
        if (r.Length < 48 || U32(r, 0) != 0x454C4946 || U32(r, 0x18) > r.Length) return false;
        int flags = U16(r, 0x16), used = (int)U32(r, 0x18), parent = 0, ns = -1;
        string? name = null;
        HashSet<long>? ext = null;
        bool hasData = false, hasList = false;
        long size = 0, alloc = 0, modified = 0, accessed = 0;

        for (int off = U16(r, 0x14); off + 16 <= used;)
        {
            uint type = U32(r, off);
            int len = (int)U32(r, off + 4);
            if (type == End || len < 24 || len > used - off) break;
            var a = r.Slice(off, len);
            off += len;

            bool resident = a[8] == 0;
            Span<byte> v = default;
            if (resident)
            {
                int vo = U16(a, 0x14), vl = (int)U32(a, 0x10);
                if (vl < 0 || vo > len - vl) continue;
                v = a.Slice(vo, vl);
            }

            switch (type)
            {
                case StandardInfo when v.Length >= 0x20:
                    modified = I64(v, 0x08);
                    accessed = I64(v, 0x18);
                    break;
                case AttrList:
                    hasList = true;
                    for (int p = 0, el; p + 0x1A <= v.Length && (el = U16(v, p + 4)) >= 0x1A; p += el)
                        if (U32(v, p) is FileName or Data && (I64(v, p + 0x10) & M48) is var frn && frn != U32(r, 0x2C))
                            (ext ??= []).Add(frn);
                    break;
                case FileName when v.Length >= 0x42 && 0x42 + v[0x40] * 2 <= v.Length:
                    // Prefer the long (Win32/POSIX) name over the 8.3 DOS alias (namespace 2).
                    if (name == null || (ns == 2 && v[0x41] != 2))
                    {
                        name = Encoding.Unicode.GetString(v.Slice(0x42, v[0x40] * 2));
                        ns = v[0x41];
                        parent = (int)Math.Min(I64(v, 0) & M48, int.MaxValue);
                    }
                    break;
                case Data when a[9] == 0: // unnamed stream only; ADS are ignored
                    // Resident data lives inside the already-counted $MFT, with no clusters of its own.
                    if (resident) { hasData = true; size = v.Length; alloc = 0; }
                    else if (len >= 0x40 && I64(a, 0x10) == 0) // first extent carries the sizes
                    {
                        hasData = true;
                        size = Math.Max(0, I64(a, 0x30));
                        // Compressed/sparse attributes carry the true on-disk size at 0x40.
                        alloc = Math.Max(0, (U16(a, 0x0C) & 0x8001) != 0 && len >= 0x48 ? I64(a, 0x40) : I64(a, 0x28));
                    }
                    break;
            }
        }
        rec = new((flags & 1) != 0, (flags & 2) != 0, (int)Math.Min(I64(r, 0x20) & M48, int.MaxValue), hasList, name, parent,
                  hasData, size, alloc, modified, accessed, ext?.ToArray());
        return true;
    }

    /// Extents (in clusters) and byte length of the unnamed $DATA attribute in a fixed-up record.
    public static (List<(long Lcn, long Len)> Runs, long Bytes) MftDataRuns(Span<byte> r)
    {
        if (r.Length < 48 || U32(r, 0x18) < 48 || U32(r, 0x18) > r.Length) throw new InvalidOperationException("Corrupt $MFT record length");
        r = r[..(int)U32(r, 0x18)];
        for (int off = U16(r, 0x14); off + 16 <= r.Length;)
        {
            uint type = U32(r, off);
            int len = (int)U32(r, off + 4);
            if (type == End || len < 24 || len > r.Length - off) break;
            var a = r.Slice(off, len);
            off += len;
            if (type != Data || a[8] == 0 || a[9] != 0) continue;
            if (a.Length < 0x40) throw new InvalidOperationException("Corrupt $MFT $DATA attribute");

            var runs = new List<(long, long)>();
            long lcn = 0;
            int p = U16(a, 0x20);
            if (p < 0x40 || p >= a.Length) throw new InvalidOperationException("Corrupt $MFT run offset");
            while (p < a.Length && a[p] != 0)
            {
                int ls = a[p] & 0xF, os = a[p] >> 4;
                if (ls is 0 or > 8 || os > 8 || p + 1 + ls + os > a.Length) throw new InvalidOperationException("Corrupt $MFT run list");
                p++;
                long count = Le(a.Slice(p, ls), false);
                if (count <= 0) throw new InvalidOperationException("Corrupt $MFT run length");
                p += ls;
                if (os == 0) { runs.Add((-1, count)); continue; } // sparse
                lcn = checked(lcn + Le(a.Slice(p, os), true));
                if (lcn < 0) throw new InvalidOperationException("Corrupt $MFT cluster number");
                p += os;
                runs.Add((lcn, count));
            }
            if (p == a.Length || runs.Count == 0) throw new InvalidOperationException("Incomplete $MFT run list");
            return (runs, I64(a, 0x30));
        }
        throw new InvalidOperationException("$MFT has no $DATA attribute");
    }

    static long Le(ReadOnlySpan<byte> b, bool signed)
    {
        long v = 0;
        for (int i = 0; i < b.Length; i++) v |= (long)b[i] << (8 * i);
        if (signed && b.Length is > 0 and < 8 && (b[^1] & 0x80) != 0) v |= -1L << (8 * b.Length);
        return v;
    }

    internal static ushort U16(ReadOnlySpan<byte> b, int o) => ReadUInt16LittleEndian(b[o..]);
    internal static uint U32(ReadOnlySpan<byte> b, int o) => ReadUInt32LittleEndian(b[o..]);
    internal static long I64(ReadOnlySpan<byte> b, int o) => ReadInt64LittleEndian(b[o..]);
}
