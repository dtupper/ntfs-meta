using System.IO.Enumeration;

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
        if (r is not { } x)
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
        if (!r.InUse) { if (r.Base == 0) nodes[i] = default; return; }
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
            var order = new List<int>(Math.Min(n, 65536)) { Root };
            for (int k = 0; k < order.Count; k++)
                for (int c = head[order[k]]; c >= 0; c = next[c])
                    order.Add(c);

            for (int k = order.Count - 1; k >= 0; k--)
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

    public object Summary() => Read(() =>
    {
        var d = new DriveInfo(vol.Drive);
        int dirs = 0;
        foreach (ref var x in nodes.AsSpan()) if (x.Live && x.Dir) dirs++;
        return new
        {
            volume = $"{vol.Drive}:\\",
            capacity = Human(d.TotalSize),
            used = Human(d.TotalSize - d.TotalFreeSpace),
            free = Human(d.TotalFreeSpace),
            indexed = Human(Root < total.Length ? total[Root] : 0),
            files = Root < files.Length ? files[Root] : 0,
            dirs,
            mft_records = nodes.Length,
            journal_changes = changes,
            last_change = changes > 0 ? lastChange.ToString("s") : null,
            error, // set while the journal is lost and rescans are failing: results are stale
        };
    });

    public object List(string path, int limit) => Read(() =>
    {
        int r = Resolve(path);
        var children = new List<int>();
        for (int c = head[r]; c >= 0; c = next[c])
            if (nodes[c].Live && nodes[c].Name != null) children.Add(c);
        return new
        {
            path = PathOf(r),
            size = Human(total[r]),
            files = files[r],
            entries = children.OrderByDescending(c => total[c]).Take(limit).Select(c => Entry(c, false)).ToList(),
            omitted = Math.Max(0, children.Count - limit),
        };
    });

    public object Largest(string path, int limit, string? ext, int olderThanDays) => Read(() =>
    {
        long cutoff = long.MaxValue;
        if (olderThanDays > 0)
        {
            long now = DateTime.UtcNow.ToFileTimeUtc();
            long maxDays = now / TimeSpan.TicksPerDay;
            cutoff = olderThanDays >= maxDays ? 0 : now - olderThanDays * TimeSpan.TicksPerDay;
        }
        string? targetExt = ext?.TrimStart('.');
        var hits = FilesUnder(Resolve(path))
            .Where(i => (olderThanDays <= 0 || (nodes[i].Modified > 0 && nodes[i].Modified < cutoff))
                && (targetExt == null || ExtMatches(nodes[i].Name!, targetExt)))
            .ToList();
        return new
        {
            matched = hits.Count,
            matched_size = Human(hits.Sum(i => nodes[i].Alloc)),
            files = hits.OrderByDescending(i => nodes[i].Alloc).Take(limit).Select(i => Entry(i, true)).ToList(),
        };
    });

    public object Extensions(string path, int limit) => Read(() =>
        FilesUnder(Resolve(path))
            .GroupBy(i => Ext(nodes[i].Name!))
            .Select(g => (ext: g.Key, bytes: g.Sum(i => nodes[i].Alloc), count: g.Count()))
            .OrderByDescending(g => g.bytes).Take(limit)
            .Select(g => new { g.ext, size = Human(g.bytes), bytes = g.bytes, g.count })
            .ToList());

    public object Duplicates(string path, long minBytes, int limit) => Read(() =>
    {
        long floor = Math.Max(0, minBytes);
        return FilesUnder(Resolve(path))
            .Where(i => nodes[i].Size >= floor)
            .GroupBy(i => (nodes[i].Size, nodes[i].Name!.ToLowerInvariant()))
            .Where(g => g.Count() > 1)
            .Select(g => (g, wasted: g.Sum(i => nodes[i].Alloc) - g.Max(i => nodes[i].Alloc)))
            .OrderByDescending(d => d.wasted).Take(limit)
            .Select(d => new
            {
                name = nodes[d.g.First()].Name,
                size = Human(nodes[d.g.First()].Size),
                copies = d.g.Count(),
                wasted = Human(d.wasted),
                paths = d.g.Take(10).Select(PathOf).ToList(),
            })
            .ToList();
    });

    public object Find(string pattern, string path, int limit) => Read(() =>
        Under(Resolve(path))
            .Where(i => i != Root && nodes[i].Live && nodes[i].Name != null && FileSystemName.MatchesSimpleExpression(pattern, nodes[i].Name, ignoreCase: true))
            .OrderByDescending(i => nodes[i].Dir ? total[i] : nodes[i].Alloc).Take(limit)
            .Select(i => Entry(i, true))
            .ToList());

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

    static string Human(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double v = bytes;
        int u = 0;
        for (; v >= 1024 && u < units.Length - 1; u++) v /= 1024;
        return $"{v:0.#} {units[u]}";
    }
}
