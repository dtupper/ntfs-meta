using System.Buffers;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

struct Node
{
    public string? Name;
    public int Parent;
    public long Size, Alloc, Modified, Accessed;
    public bool Live, Dir;
}

/// In-memory copy of the MFT kept current from the USN journal, plus the read-only queries over it.
/// Directory totals are derived lazily: changes only mark the index dirty.
sealed class Index(Volume vol)
{
    const int Root = 5;
    const long RebuildInterval = 2000; // ms; under constant churn, totals lag by at most this much

    readonly object gate = new();
    Node[] nodes = [];
    int[] head = [], next = [];
    long[] total = [], newest = [];
    int[] files = [];
    bool dirty, hasBuilt;
    long journalId, usn, changes, built;
    DateTime lastChange;
    string? error;

    public int Count => nodes.Length;

    public void Load()
    {
        var (id, next) = vol.QueryJournal(); // before Reload/Scan so MFT growth and changes during startup aren't missed
        vol.Reload(); // the MFT may have grown since the last scan
        var n = new Node[vol.RecordCount];
        vol.Scan((i, raw) => { if (Mft.Parse(raw, out var r)) Apply(n, i, r); });
        lock (gate) { nodes = n; journalId = id; usn = next; dirty = true; hasBuilt = false; built = 0; error = null; }
    }

    /// Follows the USN journal forever; falls back to a full rescan if the journal is lost.
    public void Watch()
    {
        while (true)
        {
            try
            {
                var changed = vol.ReadJournal(journalId, ref usn);
                var recs = changed.Where(f => f < int.MaxValue).SelectMany(f => Fetch((int)f)).ToList(); // I/O outside the lock
                lock (gate)
                {
                    dirty = true;
                    foreach (var (i, r) in recs) Refresh(i, r);
                    changes += changed.Count;
                    lastChange = DateTime.Now;
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"journal: {e.Message}; rescanning");
                lock (gate) error = e.Message;
                Thread.Sleep(5000);
                try { Load(); } catch (Exception e2) { Console.Error.WriteLine($"rescan failed: {e2.Message}"); }
            }
        }
    }

    /// A record plus any extension records its attribute list points to (journal entries name only the base).
    List<(int, MftRecord?)> Fetch(int i)
    {
        var raw = vol.ReadRecord(i);
        MftRecord? r = raw != null && Mft.Parse(raw, out var p) ? p : null;
        var all = new List<(int, MftRecord?)> { (i, r) };
        foreach (long e in r?.Ext ?? [])
            if (e < int.MaxValue && vol.ReadRecord(e) is { } x && Mft.Parse(x, out var q)) all.Add(((int)e, q));
        return all;
    }

    void Refresh(int i, MftRecord? r)
    {
        if (i < 0) return;
        if (r is not { } x || !x.InUse)
        {
            if (i < nodes.Length) nodes[i] = default;
            return;
        }
        if (i >= nodes.Length)
        {
            long grown = Math.Min(Array.MaxLength, Math.Max((long)i + 1, (long)i + i / 4 + 1024));
            if (grown <= i) return;
            Array.Resize(ref nodes, (int)grown);
        }
        if (x.Base == 0 && x.Name == null && x.Ext != null) nodes[i].Name = null; // name lives in an extension, re-applied next
        Apply(nodes, i, x);
    }

    static void Apply(Node[] nodes, int i, in MftRecord r)
    {
        if (!r.InUse) { nodes[i] = default; return; }
        if (r.Base != 0) // extension record: contributes attributes that overflowed its base record
        {
            nodes[i] = default; // clear if this slot previously held a base record
            if (r.Base == i || r.Base >= nodes.Length) return;
            ref var b = ref nodes[r.Base];
            if (r.HasData) (b.Size, b.Alloc) = (r.Size, r.Alloc);
            if (r.Name != null && b.Name == null) (b.Name, b.Parent) = (r.Name, r.Parent);
            return;
        }
        ref var x = ref nodes[i];
        (x.Live, x.Dir, x.Modified, x.Accessed) = (true, r.Dir, r.Modified, r.Accessed);
        if (r.Name != null) (x.Name, x.Parent) = (r.Name, r.Parent);
        if (r.HasData) (x.Size, x.Alloc) = (r.Size, r.Alloc);
        else if (!r.HasList) (x.Size, x.Alloc) = (0, 0); // with an attribute list, $DATA may live elsewhere
    }

    void Rebuild()
    {
        int n = nodes.Length;
        if (head.Length != n)
        {
            head = new int[n];
            next = new int[n];
            total = new long[n];
            newest = new long[n];
            files = new int[n];
        }
        else
        {
            Array.Clear(total);
            Array.Clear(newest);
            Array.Clear(files);
        }
        Array.Fill(head, -1);
        Array.Fill(next, -1);

        for (int i = 0; i < n; i++)
        {
            ref var x = ref nodes[i];
            if (!x.Live || x.Name == null || i == Root || x.Parent < 0 || x.Parent >= n || !nodes[x.Parent].Live) continue;
            next[i] = head[x.Parent];
            head[x.Parent] = i;
        }

        if (Root < n && nodes[Root].Live)
        {
            var order = ArrayPool<int>.Shared.Rent(n);
            try
            {
                int count = 0;
                order[count++] = Root;
                for (int k = 0; k < count; k++)
                    for (int c = head[order[k]]; c >= 0; c = next[c])
                        order[count++] = c;

                for (int k = count - 1; k >= 0; k--)
                {
                    int u = order[k];
                    ref var x = ref nodes[u];
                    if (!x.Dir)
                    {
                        total[u] += x.Alloc;
                        files[u]++;
                        if (x.Modified > newest[u]) newest[u] = x.Modified;
                    }
                    if (u != Root)
                    {
                        int p = x.Parent;
                        total[p] += total[u];
                        files[p] += files[u];
                        if (newest[u] > newest[p]) newest[p] = newest[u];
                    }
                }
            }
            finally { ArrayPool<int>.Shared.Return(order); }
        }

        (dirty, hasBuilt, built) = (false, true, Environment.TickCount64);
    }

    T Read<T>(Func<T> query)
    {
        lock (gate)
        {
            if (dirty && (!hasBuilt || Environment.TickCount64 - built >= RebuildInterval)) Rebuild();
            return query();
        }
    }

    // ---- queries -------------------------------------------------------------------------------

    public object Summary()
    {
        var d = new DriveInfo(vol.Drive);
        long cap = d.TotalSize, free = d.TotalFreeSpace;
        return Read(() =>
        {
            int dirs = 0;
            foreach (ref var x in nodes.AsSpan()) if (x.Live && x.Dir) dirs++;
            return new
            {
                volume = $"{vol.Drive}:\\",
                capacity = Human(cap),
                used = Human(cap - free),
                free = Human(free),
                indexed = Human(Root < total.Length ? total[Root] : 0),
                files = Root < files.Length ? files[Root] : 0,
                dirs,
                mft_records = nodes.Length,
                journal_changes = changes,
                last_change = changes > 0 ? lastChange.ToString("s") : null,
                error, // set while the journal is lost and rescans are failing: results are stale
            };
        });
    }

    public object List(string path, int limit) => Read(() =>
    {
        int r = Resolve(path);
        var top = new PriorityQueue<int, long>();
        int childCount = 0;
        for (int c = head[r]; c >= 0; c = next[c])
        {
            if (!nodes[c].Live || nodes[c].Name == null) continue;
            childCount++;
            EnqueueTop(top, c, total[c], limit);
        }
        var entries = DrainDescending(top).Select(c => Entry(c, false)).ToList();
        return new
        {
            path = PathOf(r),
            size = Human(total[r]),
            files = files[r],
            entries,
            omitted = Math.Max(0, childCount - entries.Count),
        };
    });

    public object Largest(string path, int limit, string? ext, int olderThanDays, int newerThanDays = 0) => Read(() =>
    {
        long now = (olderThanDays > 0 || newerThanDays > 0) ? DateTime.UtcNow.ToFileTimeUtc() : 0;
        long maxDays = now / TimeSpan.TicksPerDay;
        long olderCutoff = olderThanDays > 0 ? (olderThanDays >= maxDays ? 0 : now - olderThanDays * TimeSpan.TicksPerDay) : long.MaxValue;
        long newerCutoff = newerThanDays > 0 ? (newerThanDays >= maxDays ? 0 : now - newerThanDays * TimeSpan.TicksPerDay) : 0;
        string? targetExt = ext?.TrimStart('.');
        var top = new PriorityQueue<int, long>();
        int matched = 0;
        long matchedSize = 0;
        foreach (int i in FilesUnder(Resolve(path)))
        {
            ref var x = ref nodes[i];
            if (olderThanDays > 0 && (x.Modified <= 0 || x.Modified >= olderCutoff)) continue;
            if (newerThanDays > 0 && (x.Modified <= 0 || x.Modified < newerCutoff)) continue;
            if (targetExt != null && !ExtMatches(x.Name!, targetExt)) continue;
            matched++;
            matchedSize += x.Alloc;
            EnqueueTop(top, i, x.Alloc, limit);
        }
        return new
        {
            matched,
            matched_size = Human(matchedSize),
            files = DrainDescending(top).Select(i => Entry(i, true)).ToList(),
        };
    });

    public object Extensions(string path, int limit) => Read(() =>
    {
        var byExt = new Dictionary<string, (long Bytes, int Count)>();
        foreach (int i in FilesUnder(Resolve(path)))
        {
            ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(byExt, Ext(nodes[i].Name!), out _);
            entry.Bytes += nodes[i].Alloc;
            entry.Count++;
        }
        var top = new PriorityQueue<(string Ext, long Bytes, int Count), long>();
        foreach (var (ext, stats) in byExt)
            EnqueueTop(top, (ext, stats.Bytes, stats.Count), stats.Bytes, limit);
        return DrainDescending(top)
            .Select(g => new { ext = g.Ext, size = Human(g.Bytes), bytes = g.Bytes, count = g.Count })
            .ToList();
    });

    public object Duplicates(string path, long minBytes, int limit) => Read(() =>
    {
        long floor = Math.Max(0, minBytes);
        var groups = new Dictionary<(long Size, string Name), List<int>>(DupKeyComparer.Instance);
        foreach (int i in FilesUnder(Resolve(path)))
        {
            ref var x = ref nodes[i];
            if (x.Size < floor) continue;
            ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(groups, (x.Size, x.Name!), out _);
            (list ??= []).Add(i);
        }
        var top = new PriorityQueue<(List<int> Group, long Wasted), long>();
        foreach (var g in groups.Values)
        {
            if (g.Count <= 1) continue;
            long sumAlloc = 0, maxAlloc = 0;
            foreach (int i in g)
            {
                long a = nodes[i].Alloc;
                sumAlloc += a;
                if (a > maxAlloc) maxAlloc = a;
            }
            long wasted = sumAlloc - maxAlloc;
            EnqueueTop(top, (g, wasted), wasted, limit);
        }
        return DrainDescending(top)
            .Select(d => new
            {
                name = nodes[d.Group[0]].Name,
                size = Human(nodes[d.Group[0]].Size),
                copies = d.Group.Count,
                wasted = Human(d.Wasted),
                paths = d.Group.Take(10).Select(PathOf).ToList(),
            })
            .ToList();
    });

    public object Find(string pattern, string path, int limit) => Read(() =>
    {
        var top = new PriorityQueue<int, long>();
        foreach (int i in Under(Resolve(path)))
        {
            ref var x = ref nodes[i];
            if (i == Root || !x.Live || x.Name == null) continue;
            if (!FileSystemName.MatchesSimpleExpression(pattern, x.Name, ignoreCase: true)) continue;
            EnqueueTop(top, i, x.Dir ? total[i] : x.Alloc, limit);
        }
        return DrainDescending(top).Select(i => Entry(i, true)).ToList();
    });

    // ---- helpers -------------------------------------------------------------------------------

    object Entry(int i, bool fullPath)
    {
        ref var x = ref nodes[i];
        long bytes = x.Dir ? total[i] : x.Alloc;
        return new
        {
            path = fullPath ? PathOf(i) : null,
            name = fullPath ? null : x.Name,
            type = x.Dir ? "dir" : "file",
            size = Human(bytes),
            bytes,
            files = x.Dir ? files[i] : (int?)null,
            modified = Date(x.Dir ? newest[i] : x.Modified), // dirs: newest file modification inside
            accessed = x.Dir ? null : Date(x.Accessed),
        };
    }

    int Resolve(string path)
    {
        if (Root >= head.Length) throw new ArgumentException($"Path not found: {path}");
        int cur = Root;
        foreach (var part in path.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (cur == Root && part.EndsWith(':'))
            {
                if (part.Length != 2 || char.ToUpperInvariant(part[0]) != vol.Drive[0])
                    throw new ArgumentException($"Path is not on volume {vol.Drive}: {path}");
                continue;
            }
            int found = -1;
            for (int c = head[cur]; c >= 0; c = next[c])
                if (nodes[c].Live && string.Equals(nodes[c].Name, part, StringComparison.OrdinalIgnoreCase)) { found = c; break; }
            if (found < 0) throw new ArgumentException($"Path not found: {path}");
            cur = found;
        }
        return cur;
    }

    string PathOf(int i)
    {
        var parts = new List<string>();
        for (int depth = 0; i != Root && depth < 256 && i >= 0 && i < nodes.Length; depth++, i = nodes[i].Parent)
        {
            if (nodes[i].Name is not { } name) break;
            parts.Add(name);
        }
        parts.Reverse();
        return $"{vol.Drive}:\\" + string.Join('\\', parts);
    }

    IEnumerable<int> Under(int root)
    {
        var stack = new Stack<int>();
        stack.Push(root);
        while (stack.TryPop(out int i))
        {
            yield return i;
            for (int c = head[i]; c >= 0; c = next[c]) stack.Push(c);
        }
    }

    // Between rebuilds, kids may still list records the journal has since freed.
    IEnumerable<int> FilesUnder(int root) => Under(root).Where(i => !nodes[i].Dir && nodes[i].Live && nodes[i].Name != null);

    static string Ext(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot > 0 && dot < name.Length - 1 ? name[(dot + 1)..].ToLowerInvariant() : "(none)";
    }

    static bool ExtMatches(string name, string targetExt)
    {
        int dot = name.LastIndexOf('.');
        ReadOnlySpan<char> actual = dot > 0 && dot < name.Length - 1 ? name.AsSpan(dot + 1) : "(none)";
        return actual.Equals(targetExt, StringComparison.OrdinalIgnoreCase);
    }

    static string? Date(long fileTime) =>
        fileTime is > 0 and <= MaxFileTime ? DateTime.FromFileTimeUtc(fileTime).ToString("yyyy-MM-dd") : null;

    const long MaxFileTime = 2650467743999999999; // 9999-12-31, the DateTime limit

    static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    static string Human(long bytes)
    {
        double v = bytes;
        int u = 0;
        for (; v >= 1024 && u < Units.Length - 1; u++) v /= 1024;
        return $"{v:0.#} {Units[u]}";
    }

    static void EnqueueTop<T>(PriorityQueue<T, long> pq, T item, long score, int limit)
    {
        if (limit <= 0) return;
        if (pq.Count < limit) pq.Enqueue(item, score);
        else if (pq.TryPeek(out _, out long min) && score > min) pq.EnqueueDequeue(item, score);
    }

    static List<T> DrainDescending<T>(PriorityQueue<T, long> pq)
    {
        var list = new List<T>(pq.Count);
        while (pq.Count > 0) list.Add(pq.Dequeue());
        list.Reverse();
        return list;
    }

    sealed class DupKeyComparer : IEqualityComparer<(long Size, string Name)>
    {
        public static readonly DupKeyComparer Instance = new();
        public bool Equals((long Size, string Name) x, (long Size, string Name) y) =>
            x.Size == y.Size && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((long Size, string Name) obj) =>
            HashCode.Combine(obj.Size, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }
}
