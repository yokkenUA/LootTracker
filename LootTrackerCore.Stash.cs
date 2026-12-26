namespace LootTracker
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using GameHelper;
    using ImGuiNET;
    using Newtonsoft.Json;

    // ── Stash tab profit: persisted model ────────────────────────────────
    // One server inventory of a tracked tab (a tab with sub-stashes has one per sub-stash).
    public sealed class StashSubSnap
    {
        public Dictionary<string, long> Baseline { get; set; } = new();
        public Dictionary<string, long> Last { get; set; } = new();
        public DateTime LastSeenUtc { get; set; }

        // False until the first stable snapshot was taken; "no baseline" is never "Baseline is empty".
        public bool HasBaseline { get; set; }

        // First seen more than 60 s after the session start (earlier deposits are not counted).
        public bool Late { get; set; }

        // Torn-read guard: the snapshot waiting for a confirming second read >= 500 ms later.
        [JsonIgnore]
        public Dictionary<string, long>? PendingSnap { get; set; }

        [JsonIgnore]
        public DateTime PendingUtc { get; set; }
    }

    public sealed class StashTabState
    {
        public string Name { get; set; } = "";
        public int Index { get; set; }
        public Dictionary<string, StashSubSnap> Subs { get; set; } = new(); // key = SubKey
    }

    public sealed class StashSessionState
    {
        public DateTime StartUtc { get; set; }
        public Dictionary<string, StashTabState> Tabs { get; set; } = new(); // key = TabKey
    }

    internal sealed record OpenTab(string TabKey, string Name, int Index, IntPtr Group);

    // Cached per-item facts of one inventory slot (R11): re-read fully only when the entity or its details change.
    internal readonly record struct StashItemCacheEntry(
        IntPtr Entity, IntPtr Details, IntPtr StackComponent, string Key, int Stack, bool Valid);

    public sealed partial class LootTrackerCore
    {
        // ── Offsets (1.0.1; see PLAN_lt-stash F1–F7, A15) ────────────────────────────────────────
        // Stash panel (GameUi.LeftPanel -> [2] -> [0]): top-level tab-entry pointer vector begin (end at +8). F4.
        private const int StashPanelTabVecOffset = 0x5B8;
        // Tab entry: global tab index (u16, unique across folder levels). F4/A15.
        private const int TabEntryIndexOffset = 0x0A;
        // Tab entry: std::wstring tab name. F4.
        private const int TabEntryNameOffset = 0x10;
        // Tab entry: pointer to the tab's UI content group (visible only for the open tab). F4.
        private const int TabEntryGroupOffset = 0x40;
        // Folder vs tab: tab entries are a smaller class, so +0x158.. of a plain tab is past its end (garbage).
        // A folder is told apart by class (vtable) at runtime: tab class = the majority vtable of the top-level
        // entries; a folder = other class whose child vector holds only tab-class entries. No hardcoded vtable.
        // Folder entry: child-entry vector begin/end (+0x160/+0x168). A15.
        private const int TabEntryChildVecOffset = 0x160;
        // Bytes read per tab entry (covers the child vector end).
        private const int TabEntryReadSize = 0x170;
        // InventoryStruct: inventory type (u16; not unique per tab). F3.
        private const int InvTypeOffset = 0x140;
        // InventoryStruct: sub-stash key within the type (u32). F3.
        private const int InvSubKeyOffset = 0x158;
        // First stash inventory id, observed in two areas on 1.0.1. Patch-sensitive. A6.
        private const int FirstDynamicInventoryId = 0xA5;
        // UI element window scanned for inventory pointers (observed hits 0x680/0x690/0x740). F5/R10.
        private const int UiScanWindowStart = 0x600;
        private const int UiScanWindowLen = 0x200;

        private const int StashMaxTabEntries = 128;
        private const int StashMaxChildEntries = 64;
        private const int StashScanMaxElements = 4000;

        // ── Live state (not persisted) ───────────────────────────────────────────────────────────
        private StashSessionState stash = new() { StartUtc = DateTime.UtcNow };
        private readonly Dictionary<IntPtr, (string TabKey, string SubKey)> invOwner = new();
        private readonly HashSet<IntPtr> stashDisowned = new();
        private readonly Dictionary<IntPtr, Dictionary<IntPtr, StashItemCacheEntry>> stashItemCache = new();
        private readonly Dictionary<IntPtr, DateTime> stashInvFirstSeen = new();
        private readonly HashSet<IntPtr> stashKnownSet = new();
        private readonly HashSet<string> stashLoggedOnce = new(StringComparer.Ordinal);
        private List<(int Id, IntPtr Ptr)> stashInvList = new();
        private long stashInvSig;
        private DateTime nextStashInvListUtc = DateTime.MinValue;
        private DateTime nextStashReadUtc = DateTime.MinValue;
        private DateTime nextStashRetryUtc = DateTime.MinValue;
        private DateTime nextStashPresentUtc = DateTime.MinValue;
        private string stashAreaHash = string.Empty;
        private DateTime zoneEnterUtc = DateTime.UtcNow;
        private string? lastLearnTabKey;
        private long lastLearnInvSig;
        private int stashTrackedVersion;
        private int lastLearnTrackedVersion = -1;
        private int stashRoundRobin;
        private OpenTab? stashOpenTab;
        // Scope (user 2026-12-24): only the currency tab and plain normal/quad tabs are trackable — one
        // inventory of type 0x12 (currency) or 0x4C (normal/quad). Specialised tabs (fragment, map, unique,
        // essence, runes...) have sub-stashes / affinity deposits into unloaded parts and are not supported.
        private static readonly HashSet<int> SupportedInvTypes = new() { 0x12, 0x4C };

        // Guild stash (tester capture 2026-12-26, game 1.0.1). Same panel layout as the private stash, but
        // the guild tab inventories are NOT in PlayerInventories: the stash panel holds a holder object at
        // +0x690 (its address survives zone changes) with +0x18 = PlayerData and +0x28 = vector<Entry*>;
        // Entry +0x00 = holder, +0x08 = InventoryStruct (same layout and types as private tabs: currency 0x12,
        // normal 0x4C). Entries are appended per tab as it is opened and cleared on a zone change; the counts
        // update live while the stash is closed. PlayerInventories ids 0x80000000.. are NOT guild tabs.
        private const int StashPanelGuildHolderOffset = 0x690;
        private const int GuildHolderPlayerDataOffset = 0x18;
        private const int GuildHolderEntryVecOffset = 0x28;
        private const int GuildEntryInventoryOffset = 0x08;
        private const int GuildMaxEntries = 64;
        // Validated holders (private and guild panels may each have one; private inventories are filtered out
        // because they are already in PlayerInventories). Kept across zones, dropped when they stop validating.
        private readonly HashSet<IntPtr> guildHolders = new();
        private IntPtr lastPlayerData;
        private readonly HashSet<IntPtr> stashGuildInvs = new();
        // Kind of the open stash, learned from the open tab's inventory (null = not known yet / closed).
        private bool? stashIsGuild;
        private string? supportTabKey;
        private long supportInvSig;
        private bool openTabSupported;
        private IntPtr stashFrame;
        private HashSet<string>? stashPresentKeys;

        private sealed class TabEntry
        {
            public IntPtr Ptr;
            public long Vtable;
            public int Index;
            public IntPtr Group;
            public List<TabEntry>? Children;
        }

        // ── Reader: panel / tabs ─────────────────────────────────────────────────────────────────
        private IntPtr ReadChildAt(IntPtr parent, int index)
        {
            if (!this.TryReadStdVector(parent + UiChildrenOffset, out var first, out var last))
            {
                return IntPtr.Zero;
            }

            long n = ((long)last - (long)first) / 8;
            if (n <= index || n > 4000)
            {
                return IntPtr.Zero;
            }

            return this.ReadPtr(first + (index * 8));
        }

        private bool IsUiVisible(IntPtr el) =>
            this.TryReadFlagsRaw(el, out var f) && (f & UiIsVisibleMask) != 0;

        // LeftPanel -> [2] -> [0] with the own visible bit on LeftPanel, [2] and [2][0] (A9). Read fresh each call.
        private bool TryGetStashPanel(out IntPtr panel, out IntPtr frame)
        {
            panel = IntPtr.Zero;
            frame = IntPtr.Zero;
            if (!this.EnsureProcess())
            {
                return false;
            }

            IntPtr lp = Core.States.InGameStateObject?.GameUi?.LeftPanel?.Address ?? IntPtr.Zero;
            if (lp == IntPtr.Zero || !this.IsUiVisible(lp))
            {
                return false;
            }

            IntPtr c2 = this.ReadChildAt(lp, 2);
            if (c2 == IntPtr.Zero || !this.IsUiVisible(c2))
            {
                return false;
            }

            IntPtr p = this.ReadChildAt(c2, 0);
            if (p == IntPtr.Zero || !this.IsUiVisible(p))
            {
                return false;
            }

            panel = p;
            frame = this.ReadChildAt(c2, 1);
            return true;
        }

        // tabVtable == 0: read the entry only. Otherwise an entry of another class is probed as a folder.
        private bool TryReadTabEntry(IntPtr ptr, long tabVtable, out TabEntry entry)
        {
            entry = new TabEntry { Ptr = ptr };
            ulong u = (ulong)ptr;
            if (u < 0x10000 || u > 0x7FFFFFFFFFFF)
            {
                return false;
            }

            var buf = this.TryReadBytes(ptr, TabEntryReadSize, out int got);
            if (buf == null || got < TabEntryReadSize)
            {
                return false;
            }

            entry.Vtable = BitConverter.ToInt64(buf, 0);
            entry.Index = BitConverter.ToUInt16(buf, TabEntryIndexOffset);
            entry.Group = (IntPtr)BitConverter.ToInt64(buf, TabEntryGroupOffset);
            if (entry.Group == IntPtr.Zero)
            {
                return false;
            }

            if (tabVtable == 0 || entry.Vtable == tabVtable)
            {
                return true;
            }

            // Other class: a folder only if its child vector validates and holds tab-class entries only.
            // Otherwise it stays a plain entry (Children == null).
            long cb = BitConverter.ToInt64(buf, TabEntryChildVecOffset);
            long ce = BitConverter.ToInt64(buf, TabEntryChildVecOffset + 8);
            long cn = (ce - cb) / 8;
            if (cb < 0x10000 || cb > 0x7FFFFFFFFFFF || ce <= cb || ((ce - cb) % 8) != 0 || cn < 1 || cn > StashMaxChildEntries)
            {
                return true;
            }

            var cbuf = this.TryReadBytes((IntPtr)cb, (int)(cn * 8), out int cgot);
            if (cbuf == null || cgot < cn * 8)
            {
                return true;
            }

            var children = new List<TabEntry>();
            for (int i = 0; i < cn; i++)
            {
                if (!this.TryReadTabEntry((IntPtr)BitConverter.ToInt64(cbuf, i * 8), 0, out var child) ||
                    child.Vtable != tabVtable)
                {
                    return true;
                }

                children.Add(child);
            }

            entry.Children = children;
            return true;
        }

        // Validates the top-level tab vector (A9) and reads every entry. False for any non-stash panel.
        private bool TryReadTabEntries(IntPtr panel, out List<TabEntry> entries)
        {
            entries = new List<TabEntry>();
            if (!this.TryReadStdVector(panel + StashPanelTabVecOffset, out var begin, out var end))
            {
                return false;
            }

            long bytes = (long)end - (long)begin;
            long n = bytes / 8;
            if (end == begin || (bytes % 8) != 0 || ((long)begin % 8) != 0 || n < 1 || n > StashMaxTabEntries)
            {
                return false;
            }

            var buf = this.TryReadBytes(begin, (int)(n * 8), out int got);
            if (buf == null || got < n * 8)
            {
                return false;
            }

            var ptrs = new IntPtr[n];
            var vtCount = new Dictionary<long, int>();
            for (int i = 0; i < n; i++)
            {
                ptrs[i] = (IntPtr)BitConverter.ToInt64(buf, i * 8);
                if (!this.TryReadTabEntry(ptrs[i], 0, out var e))
                {
                    return false;
                }

                vtCount[e.Vtable] = vtCount.GetValueOrDefault(e.Vtable) + 1;
            }

            // Tab class = the majority vtable (folders are few); must be a strict majority.
            long tabVt = 0;
            int best = 0;
            foreach (var kv in vtCount)
            {
                if (kv.Value > best) { best = kv.Value; tabVt = kv.Key; }
            }

            if (tabVt == 0 || best * 2 <= n)
            {
                return false;
            }

            for (int i = 0; i < n; i++)
            {
                if (!this.TryReadTabEntry(ptrs[i], tabVt, out var e))
                {
                    return false;
                }

                // Entry of another class that is not a valid folder: not a tab, skip it.
                if (e.Vtable != tabVt && e.Children == null)
                {
                    continue;
                }

                entries.Add(e);
            }

            return true;
        }

        // Own visible bit of the group and of every ancestor up to the stash panel (A9).
        private bool IsGroupVisible(IntPtr group, IntPtr panel)
        {
            IntPtr node = group;
            for (int depth = 0; depth < 24; depth++)
            {
                if (!this.IsUiVisible(node))
                {
                    return false;
                }

                if (node == panel)
                {
                    return true;
                }

                node = this.ReadPtr(node + UiParentPtrOffset);
                if (node == IntPtr.Zero)
                {
                    return false;
                }
            }

            return false;
        }

        private string MakeTabKey(TabEntry e, out string name)
        {
            name = this.ReadStdWString(e.Ptr + TabEntryNameOffset);
            return $"{(this.stashIsGuild == true ? "G" : "P")}:{e.Index}:{name}";
        }

        // The open private stash tab (A15: a visible child of a folder wins, else the visible non-folder
        // top-level entry; exactly one). False when no stash is open, the panel does not validate, or the
        // resolution is ambiguous.
        private bool TryResolveOpenTab(out OpenTab tab) => this.TryResolveOpenTabEx(out tab, out _);

        private bool TryResolveOpenTabEx(out OpenTab tab, out IntPtr frame)
        {
            tab = null!;
            if (!this.TryGetStashPanel(out var panel, out frame) || !this.TryReadTabEntries(panel, out var entries))
            {
                return false;
            }

            TabEntry? found = null;
            foreach (var e in entries)
            {
                if (e.Children != null)
                {
                    foreach (var c in e.Children)
                    {
                        if (this.IsGroupVisible(c.Group, panel))
                        {
                            if (found != null) return false;
                            found = c;
                        }
                    }
                }
                else if (this.IsGroupVisible(e.Group, panel))
                {
                    if (found != null) return false;
                    found = e;
                }
            }

            if (found == null)
            {
                return false;
            }

            string key = this.MakeTabKey(found, out var name);
            tab = new OpenTab(key, name, found.Index, found.Group);
            return true;
        }

        // TabKeys of every tab in the open stash (names read; throttled by the caller). Null if not readable.
        private HashSet<string>? CollectPresentTabKeys()
        {
            if (!this.TryGetStashPanel(out var panel, out _) || !this.TryReadTabEntries(panel, out var entries))
            {
                return null;
            }

            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in entries)
            {
                if (e.Children != null)
                {
                    foreach (var c in e.Children) keys.Add(this.MakeTabKey(c, out _));
                }
                else
                {
                    keys.Add(this.MakeTabKey(e, out _));
                }
            }

            return keys;
        }

        // Inventories displayed by the tab's UI group: BFS over the subtree, scanning each element's
        // 0x600..0x800 window for pointers equal to a known stash inventory. A6: accepted when hit by >= 2
        // elements, or by an element that has children.
        private List<IntPtr> FindTabInventories(IntPtr group, IReadOnlySet<IntPtr> knownInventories)
        {
            var result = new List<IntPtr>();
            if (knownInventories.Count == 0 || group == IntPtr.Zero)
            {
                return result;
            }

            var visited = new HashSet<IntPtr> { group };
            var queue = new Queue<IntPtr>();
            queue.Enqueue(group);
            var hitElements = new Dictionary<IntPtr, int>();
            var hitWithChildren = new HashSet<IntPtr>();
            var local = new HashSet<IntPtr>();
            int processed = 0;
            while (queue.Count > 0 && processed < StashScanMaxElements)
            {
                IntPtr el = queue.Dequeue();
                processed++;

                int childCount = 0;
                if (this.TryReadStdVector(el + UiChildrenOffset, out var cf, out var cl))
                {
                    long n = ((long)cl - (long)cf) / 8;
                    if (n > 0 && n <= StashScanMaxElements)
                    {
                        childCount = (int)n;
                        var cbuf = this.TryReadBytes(cf, (int)(n * 8), out int cgot);
                        if (cbuf != null)
                        {
                            for (int i = 0; i + 8 <= cgot; i += 8)
                            {
                                long v = BitConverter.ToInt64(cbuf, i);
                                if (v >= 0x10000 && v <= 0x7FFFFFFFFFFF && visited.Add((IntPtr)v))
                                {
                                    queue.Enqueue((IntPtr)v);
                                }
                            }
                        }
                    }
                }

                var win = this.TryReadBytes(el + UiScanWindowStart, UiScanWindowLen, out int wgot);
                if (win == null)
                {
                    continue;
                }

                local.Clear();
                for (int off = 0; off + 8 <= wgot; off += 8)
                {
                    var q = (IntPtr)BitConverter.ToInt64(win, off);
                    if (knownInventories.Contains(q) && local.Add(q))
                    {
                        hitElements.TryGetValue(q, out int c);
                        hitElements[q] = c + 1;
                        if (childCount > 0) hitWithChildren.Add(q);
                    }
                }
            }

            foreach (var kv in hitElements)
            {
                if (kv.Value >= 2 || hitWithChildren.Contains(kv.Key))
                {
                    result.Add(kv.Key);
                }
            }

            return result;
        }

        // ── Reader: inventories ──────────────────────────────────────────────────────────────────
        // Partial reads are accepted; null when nothing could be read.
        private byte[]? TryReadBytes(IntPtr addr, int len, out int got)
        {
            got = 0;
            if (len <= 0 || addr == IntPtr.Zero)
            {
                return null;
            }

            var buf = new byte[len];
            ReadProcessMemory(this.processHandle, addr, buf, (uint)len, out got);
            return got > 0 ? buf : null;
        }

        private bool TryReadInvSubKey(IntPtr inv, out string subKey)
        {
            subKey = string.Empty;
            int type = this.ReadInt(inv + InvTypeOffset) & 0xFFFF;
            if (type == 0)
            {
                return false;
            }

            subKey = $"{type:X}:{(uint)this.ReadInt(inv + InvSubKeyOffset)}";
            return true;
        }

        private void StashLogOnce(string key, string msg)
        {
            if (this.stashLoggedOnce.Add(key))
            {
                Console.WriteLine("[LootTracker] " + msg);
            }
        }

        // Same item-key logic as the main inventory (BuildItemKey, stack sums, multi-cell dedupe) plus the
        // F6 validity filter. False when the item list is unreadable or slots != X*Y (A5).
        private bool TrySnapshotInventoryAt(IntPtr inv, out Dictionary<string, long> items)
        {
            items = new Dictionary<string, long>(StringComparer.Ordinal);
            if (inv == IntPtr.Zero || !this.EnsureProcess())
            {
                return false;
            }

            int bx = this.ReadInt(inv + InventoryTotalBoxesOffset);
            int by = this.ReadInt(inv + InventoryTotalBoxesOffset + 4);
            if (!this.TryReadStdVector(inv + InventoryItemListOffset, out var itFirst, out var itLast))
            {
                return false;
            }

            long slots = ((long)itLast - (long)itFirst) / 8;
            if (slots <= 0 || slots > 4096)
            {
                return false;
            }

            if (bx <= 0 || by <= 0 || (long)bx * by != slots)
            {
                this.TryReadInvSubKey(inv, out var sk);
                this.StashLogOnce("slots:" + sk, $"stash inventory {sk}: item list {slots} != {bx}x{by}, skipped");
                return false;
            }

            var buf = this.TryReadBytes(itFirst, (int)(slots * 8), out int got);
            if (buf == null || got < slots * 8)
            {
                return false;
            }

            this.stashItemCache.TryGetValue(inv, out var oldCache);
            var newCache = new Dictionary<IntPtr, StashItemCacheEntry>();
            var seen = new HashSet<long>();
            for (long i = 0; i < slots; i++)
            {
                long raw = BitConverter.ToInt64(buf, (int)(i * 8));
                if (raw < 0x10000 || raw > 0x7FFFFFFFFFFF || !seen.Add(raw))
                {
                    continue;
                }

                var invItemPtr = (IntPtr)raw;
                IntPtr entity = this.ReadPtr(invItemPtr + InventoryItemItemOffset);
                if (entity == IntPtr.Zero)
                {
                    continue;
                }

                IntPtr details = this.ReadPtr(entity + EntityDetailsPtrOffset);
                if (details == IntPtr.Zero)
                {
                    continue;
                }

                StashItemCacheEntry ce;
                if (oldCache != null && oldCache.TryGetValue(invItemPtr, out ce) && ce.Entity == entity && ce.Details == details)
                {
                    if (ce.Valid && ce.StackComponent != IntPtr.Zero)
                    {
                        int n = this.ReadInt(ce.StackComponent + StackCountOffset);
                        ce = ce with { Stack = n > 0 ? n : 1 };
                    }
                }
                else
                {
                    string path = this.ReadStdWString(details + EntityDetailsNameOffset);
                    if (!path.StartsWith("Metadata/Items", StringComparison.Ordinal))
                    {
                        ce = new StashItemCacheEntry(entity, details, IntPtr.Zero, string.Empty, 0, false);
                    }
                    else
                    {
                        this.ReadItemFacts(entity, details, out int stack, out int rarity, out var art, out var stackComp);
                        ce = new StashItemCacheEntry(entity, details, stackComp, BuildItemKey(rarity, path, art), stack, true);
                    }
                }

                newCache[invItemPtr] = ce;
                if (ce.Valid)
                {
                    items.TryGetValue(ce.Key, out var c);
                    items[ce.Key] = c + ce.Stack;
                }
            }

            this.stashItemCache[inv] = newCache;
            return true;
        }

        // ── Tracking: session state ──────────────────────────────────────────────────────────────
        private bool StashHasData() => this.stash.Tabs.Values.Any(t => t.Subs.Count > 0);

        private StashTabState EnsureStashTab(string key)
        {
            if (!this.stash.Tabs.TryGetValue(key, out var tab))
            {
                tab = new StashTabState();
                // Key shape "P:<index>:<name>".
                var parts = key.Split(':', 3);
                if (parts.Length == 3)
                {
                    int.TryParse(parts[1], out int ix);
                    tab.Index = ix;
                    tab.Name = parts[2];
                }

                this.stash.Tabs[key] = tab;
            }

            return tab;
        }

        // Settings.TrackedStashTabs is authoritative (A10): drop unknown stash tabs, add missing empty ones.
        private void ReconcileStashWithSettings()
        {
            var tracked = new HashSet<string>(this.Settings.TrackedStashTabs, StringComparer.Ordinal);
            foreach (var k in this.stash.Tabs.Keys.Where(k => !tracked.Contains(k)).ToList())
            {
                this.stash.Tabs.Remove(k);
            }

            foreach (var k in tracked)
            {
                this.EnsureStashTab(k);
            }

            if (this.stash.StartUtc == default)
            {
                this.stash.StartUtc = this.sessionStartUtc;
            }
        }

        // Called from ResetSession: restart the stash clock, empty every sub (re-created and baselined on
        // the next read), drop untracked tabs and their learned inventories (R2/R4). Learn runs next tick (R1).
        private void ResetStashSession()
        {
            this.stash.StartUtc = DateTime.UtcNow;
            var tracked = new HashSet<string>(this.Settings.TrackedStashTabs, StringComparer.Ordinal);
            foreach (var k in this.stash.Tabs.Keys.Where(k => !tracked.Contains(k)).ToList())
            {
                this.stash.Tabs.Remove(k);
            }

            foreach (var k in tracked)
            {
                this.EnsureStashTab(k).Subs.Clear();
            }

            foreach (var inv in this.invOwner.Where(kv => !tracked.Contains(kv.Value.TabKey)).Select(kv => kv.Key).ToList())
            {
                this.invOwner.Remove(inv);
            }

            this.stashTrackedVersion++;
            this.nextStashReadUtc = DateTime.MinValue;
        }

        // Ticking/unticking a tab = New session (archives the map session and restarts the timer).
        private void SetStashTabTracked(string tabKey, bool on)
        {
            var list = this.Settings.TrackedStashTabs;
            if (on)
            {
                if (!list.Contains(tabKey)) list.Add(tabKey);
            }
            else
            {
                list.RemoveAll(k => k == tabKey);
            }

            this.SaveSettings();
            this.ResetSession();
        }

        // ── Tracking: per-frame tick (learn + read) ──────────────────────────────────────────────
        private void StashTick()
        {
            if (!this.EnsureProcess())
            {
                return;
            }

            var now = DateTime.UtcNow;
            this.UpdateStashArea(now);

            bool anyTracked = this.Settings.TrackedStashTabs.Count > 0;
            OpenTab? tab = null;
            IntPtr frame = IntPtr.Zero;
            bool visible = (anyTracked || this.Settings.ShowStashTracker) && this.TryResolveOpenTabEx(out tab, out frame);
            this.stashOpenTab = visible ? tab : null;
            this.stashFrame = visible ? frame : IntPtr.Zero;
            if (!visible)
            {
                this.stashPresentKeys = null;
                this.stashIsGuild = null; // the next opened stash may be the other kind
                if (!anyTracked)
                {
                    return;
                }
            }

            bool readDue = now >= this.nextStashReadUtc;
            if ((visible && now >= this.nextStashInvListUtc) || readDue)
            {
                this.nextStashInvListUtc = now.AddMilliseconds(250);
                if (visible) this.ProbeGuildHolder();
                this.RefreshStashInvList(now);
            }

            // Present keys only once the stash kind is known (the G:/P: prefix depends on it).
            if (visible && anyTracked && this.stashIsGuild.HasValue && now >= this.nextStashPresentUtc)
            {
                this.nextStashPresentUtc = now.AddSeconds(1);
                this.stashPresentKeys = this.CollectPresentTabKeys();
            }

            if (visible && (tab!.TabKey != this.supportTabKey || this.stashInvSig != this.supportInvSig ||
                            (!this.openTabSupported && now >= this.nextStashRetryUtc)))
            {
                this.openTabSupported = this.IsSupportedTab(tab);
                this.supportTabKey = tab.TabKey;
                this.supportInvSig = this.stashInvSig;
                this.nextStashRetryUtc = now.AddSeconds(1);
            }

            if (visible && this.openTabSupported && this.Settings.TrackedStashTabs.Contains(tab!.TabKey))
            {
                bool trigger = tab.TabKey != this.lastLearnTabKey
                    || this.stashInvSig != this.lastLearnInvSig
                    || this.stashTrackedVersion != this.lastLearnTrackedVersion;
                if (!trigger && now >= this.nextStashRetryUtc && this.HasRecentUnownedInventory(now))
                {
                    trigger = true;
                }

                if (trigger)
                {
                    this.LearnOpenTab(tab);
                    this.lastLearnTabKey = tab.TabKey;
                    this.lastLearnInvSig = this.stashInvSig;
                    this.lastLearnTrackedVersion = this.stashTrackedVersion;
                    this.nextStashRetryUtc = now.AddSeconds(1);
                }
            }
            else
            {
                this.lastLearnTabKey = null;
            }

            if (readDue)
            {
                this.nextStashReadUtc = now.AddMilliseconds(1000);
                this.StashReadTick(now, visible ? tab!.TabKey : null);
            }
        }

        // Dedicated area detector (R15): never shares lastProcessedZoneHash. All stash inventories are
        // dropped by the game on a zone change, so the learned map and item caches are cleared.
        private void UpdateStashArea(DateTime now)
        {
            string h = Core.States.InGameStateObject.CurrentAreaInstance.AreaHash;
            if (string.IsNullOrEmpty(h) || h == this.stashAreaHash)
            {
                return;
            }

            this.stashAreaHash = h;
            this.zoneEnterUtc = now;
            this.invOwner.Clear();
            this.stashDisowned.Clear();
            this.stashItemCache.Clear();
            this.stashInvFirstSeen.Clear();
            this.stashKnownSet.Clear();
            this.stashInvList = new List<(int, IntPtr)>();
            this.stashInvSig = 0;
            this.lastLearnTabKey = null;
            this.lastLearnInvSig = 0;
            this.stashPresentKeys = null;
        }

        private void RefreshStashInvList(DateTime now)
        {
            if (!this.TryReadInventoryList(out var list))
            {
                return;
            }

            this.stashInvList = list;
            this.stashKnownSet.Clear();
            long sig = list.Count;
            foreach (var (id, ptr) in list)
            {
                // Signed on purpose: ids 0x80000000.. (negative) are not stash tabs.
                if (id >= FirstDynamicInventoryId && ptr != IntPtr.Zero && this.stashKnownSet.Add(ptr))
                {
                    sig = unchecked((sig * 1000003) + ptr.ToInt64());
                    if (!this.stashInvFirstSeen.ContainsKey(ptr)) this.stashInvFirstSeen[ptr] = now;
                }
            }

            // Guild tab inventories (not in PlayerInventories): from the cached holder, re-validated each time.
            this.stashGuildInvs.Clear();
            foreach (var holder in this.guildHolders.ToList())
            {
                if (!this.TryReadGuildHolder(holder, out var guildInvs))
                {
                    this.guildHolders.Remove(holder);
                }
                else
                {
                    foreach (var ptr in guildInvs)
                    {
                        if (this.stashKnownSet.Contains(ptr)) continue; // a private inventory, not a guild one
                        this.stashGuildInvs.Add(ptr);
                        this.stashKnownSet.Add(ptr);
                        sig = unchecked((sig * 1000003) + ptr.ToInt64());
                        if (!this.stashInvFirstSeen.ContainsKey(ptr)) this.stashInvFirstSeen[ptr] = now;
                    }
                }
            }

            foreach (var gone in this.stashInvFirstSeen.Keys.Where(p => !this.stashKnownSet.Contains(p)).ToList())
            {
                this.stashInvFirstSeen.Remove(gone);
                this.stashItemCache.Remove(gone);
                this.invOwner.Remove(gone);
            }

            this.stashInvSig = sig;
        }

        // Validates a guild-holder candidate (+0x18 == current PlayerData, every entry points back to the holder)
        // and returns its inventories. Zero entries is valid (cleared on a zone change, filled as tabs open).
        private bool TryReadGuildHolder(IntPtr holder, out List<IntPtr> invs)
        {
            invs = new List<IntPtr>();
            ulong u = (ulong)holder;
            if (u < 0x10000 || u > 0x7FFFFFFFFFFF || this.lastPlayerData == IntPtr.Zero ||
                this.ReadPtr(holder + GuildHolderPlayerDataOffset) != this.lastPlayerData ||
                !this.TryReadStdVector(holder + GuildHolderEntryVecOffset, out var begin, out var end))
            {
                return false;
            }

            long bytes = (long)end - (long)begin;
            if (bytes == 0)
            {
                return true;
            }

            if (bytes < 0 || (bytes % 8) != 0 || bytes / 8 > GuildMaxEntries)
            {
                return false;
            }

            for (long i = 0; i < bytes / 8; i++)
            {
                IntPtr entry = this.ReadPtr(begin + (int)(i * 8));
                if (entry == IntPtr.Zero || this.ReadPtr(entry) != holder)
                {
                    return false;
                }

                IntPtr inv = this.ReadPtr(entry + GuildEntryInventoryOffset);
                if (inv == IntPtr.Zero)
                {
                    return false;
                }

                invs.Add(inv);
            }

            return true;
        }

        // While a stash panel is open, pick up its guild holder (+0x690) if it validates.
        private void ProbeGuildHolder()
        {
            if (!this.TryGetStashPanel(out var panel, out _))
            {
                return;
            }

            IntPtr cand = this.ReadPtr(panel + StashPanelGuildHolderOffset);
            if (this.guildHolders.Count < 4 && !this.guildHolders.Contains(cand) && this.TryReadGuildHolder(cand, out _))
            {
                this.guildHolders.Add(cand);
            }
        }

        // R7: a stash inventory appended < 10 s ago that no tab owns yet.
        private bool HasRecentUnownedInventory(DateTime now)
        {
            foreach (var kv in this.stashInvFirstSeen)
            {
                if ((now - kv.Value).TotalSeconds < 10 && !this.invOwner.ContainsKey(kv.Key) && !this.stashDisowned.Contains(kv.Key))
                {
                    return true;
                }
            }

            return false;
        }

        // True when the open tab shows exactly one stash inventory of a supported type (currency / normal / quad).
        private bool IsSupportedTab(OpenTab tab)
        {
            var invs = this.FindTabInventories(tab.Group, this.stashKnownSet);
            if (invs.Count != 1)
            {
                return false;
            }

            int type = this.ReadInt(invs[0] + InvTypeOffset) & 0xFFFF;
            bool guild = this.stashGuildInvs.Contains(invs[0]);
            if (this.stashIsGuild != guild)
            {
                // Kind changed (or first known): TabKeys change prefix; recompute next tick.
                this.stashIsGuild = guild;
                this.stashPresentKeys = null;
            }

            if (guild)
            {
                int count = this.ReadInt(invs[0] + 0x190);
                this.StashLogOnce($"guild:{tab.Index}:{invs[0].ToInt64():X}",
                    $"guild tab {tab.Index} \"{tab.Name}\": inventory {invs[0].ToInt64():X} type {type:X} items {count} → {(SupportedInvTypes.Contains(type) ? "supported" : "not supported")}");
            }

            return SupportedInvTypes.Contains(type);
        }

        // Learn: map the inventories displayed by the open (tracked) tab to its TabKey/SubKey.
        private void LearnOpenTab(OpenTab tab)
        {
            this.EnsureStashTab(tab.TabKey);
            foreach (var inv in this.FindTabInventories(tab.Group, this.stashKnownSet))
            {
                if (this.stashDisowned.Contains(inv) || !this.TryReadInvSubKey(inv, out var sk))
                {
                    continue;
                }

                if (this.invOwner.TryGetValue(inv, out var owner) && owner.TabKey != tab.TabKey)
                {
                    // Claimed by two tabs: drop only the mapping (the Subs entry keeps its last value). R9.
                    this.invOwner.Remove(inv);
                    this.stashDisowned.Add(inv);
                    this.StashLogOnce("conflict:" + inv.ToInt64(), $"stash inventory {sk} claimed by two tabs, ignored");
                    continue;
                }

                this.invOwner[inv] = (tab.TabKey, sk);
            }
        }

        // Read: snapshot learned inventories. Pending/settling subs and the open tab's subs every tick;
        // the rest round-robin, at most 2 per tick (A8/R3).
        private void StashReadTick(DateTime now, string? openKey)
        {
            if (this.invOwner.Count == 0 || this.stashInvList.Count == 0)
            {
                return;
            }

            var present = new HashSet<IntPtr>();
            foreach (var ptr in this.stashKnownSet) present.Add(ptr); // private (PlayerInventories) + guild

            var must = new List<KeyValuePair<IntPtr, (string TabKey, string SubKey)>>();
            var rest = new List<KeyValuePair<IntPtr, (string TabKey, string SubKey)>>();
            foreach (var kv in this.invOwner)
            {
                if (!present.Contains(kv.Key) || !this.stash.Tabs.TryGetValue(kv.Value.TabKey, out var t))
                {
                    continue; // R4: owner tab no longer tracked
                }

                bool needs = !t.Subs.TryGetValue(kv.Value.SubKey, out var s)
                    || !s.HasBaseline || s.PendingSnap != null || s.LastSeenUtc < this.zoneEnterUtc
                    || kv.Value.TabKey == openKey;
                (needs ? must : rest).Add(kv);
            }

            var batch = new List<KeyValuePair<IntPtr, (string TabKey, string SubKey)>>(must);
            for (int i = 0; i < Math.Min(2, rest.Count); i++)
            {
                batch.Add(rest[(this.stashRoundRobin + i) % rest.Count]);
            }

            this.stashRoundRobin = rest.Count > 0 ? (this.stashRoundRobin + 2) % rest.Count : 0;

            foreach (var kv in batch)
            {
                // The pointer may have been reused for another inventory: re-validate the recorded SubKey.
                if (!this.TryReadInvSubKey(kv.Key, out var sk) || sk != kv.Value.SubKey)
                {
                    this.invOwner.Remove(kv.Key);
                    continue;
                }

                if (this.TrySnapshotInventoryAt(kv.Key, out var snap))
                {
                    this.ApplySnapshot(this.stash.Tabs[kv.Value.TabKey], kv.Value.SubKey, snap, now);
                }
            }
        }

        private void ApplySnapshot(StashTabState tab, string subKey, Dictionary<string, long> snap, DateTime now)
        {
            if (!tab.Subs.TryGetValue(subKey, out var sub))
            {
                sub = new StashSubSnap { Late = (now - this.stash.StartUtc).TotalSeconds > 60 };
                tab.Subs[subKey] = sub;
            }

            bool confirmDue = sub.PendingSnap != null && (now - sub.PendingUtc).TotalMilliseconds >= 500;
            if (!sub.HasBaseline)
            {
                // Baseline = the FIRST valid snapshot; the second one (>= 500 ms later) only guards against a
                // torn read: fewer/different items retake, additions are profit and keep the first (R3).
                if (sub.PendingSnap == null)
                {
                    sub.PendingSnap = snap;
                    sub.PendingUtc = now;
                }
                else if (confirmDue)
                {
                    if (IsSuperset(snap, sub.PendingSnap))
                    {
                        sub.Baseline = sub.PendingSnap;
                        sub.HasBaseline = true;
                        sub.PendingSnap = null;
                    }
                    else
                    {
                        sub.PendingSnap = snap;
                        sub.PendingUtc = now;
                    }
                }

                sub.Last = snap;
                sub.LastSeenUtc = now;
                return;
            }

            if (sub.LastSeenUtc < this.zoneEnterUtc)
            {
                // First read after a re-learn in a new zone: accept it only once two reads agree (A5).
                if (sub.PendingSnap == null)
                {
                    sub.PendingSnap = snap;
                    sub.PendingUtc = now;
                }
                else if (confirmDue)
                {
                    if (IsSuperset(snap, sub.PendingSnap) && IsSuperset(sub.PendingSnap, snap))
                    {
                        sub.Last = snap;
                        sub.LastSeenUtc = now;
                        sub.PendingSnap = null;
                    }
                    else
                    {
                        sub.PendingSnap = snap;
                        sub.PendingUtc = now;
                    }
                }

                return;
            }

            sub.Last = snap;
            sub.LastSeenUtc = now;
        }

        // every key of `sub` is present in `all` with at least the same count.
        private static bool IsSuperset(Dictionary<string, long> all, Dictionary<string, long> sub)
        {
            foreach (var kv in sub)
            {
                if (!all.TryGetValue(kv.Key, out var v) || v < kv.Value)
                {
                    return false;
                }
            }

            return true;
        }

        // ── Valuation ────────────────────────────────────────────────────────────────────────────
        private double StashTabProfitEx(StashTabState tab)
        {
            double sum = 0;
            foreach (var sub in tab.Subs.Values)
            {
                if (sub.HasBaseline)
                {
                    sum += this.ValueOf(Diff(sub.Last, sub.Baseline), out _, out _);
                }
            }

            return sum;
        }

        // Net diff of one tracked tab (all its subs) vs the baseline.
        private Dictionary<string, long> StashTabDiff(StashTabState tab)
        {
            var sum = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var sub in tab.Subs.Values)
            {
                if (!sub.HasBaseline) continue;
                foreach (var kv in Diff(sub.Last, sub.Baseline))
                {
                    sum[kv.Key] = sum.GetValueOrDefault(kv.Key) + kv.Value;
                }
            }

            return sum;
        }

        private static string StashTabDisplayName(string tabKey, StashTabState? tab)
        {
            if (!string.IsNullOrEmpty(tab?.Name))
            {
                return tabKey.StartsWith("G:", StringComparison.Ordinal) ? "[G] " + tab!.Name : tab!.Name;
            }

            var parts = tabKey.Split(':', 3);
            string n = parts.Length == 3 ? parts[2] : tabKey;
            return tabKey.StartsWith("G:", StringComparison.Ordinal) ? "[G] " + n : n;
        }

        // Live priced view of one tracked tab (loot window). Null when the tab is no longer tracked.
        private SessionMap? BuildStashTabMap(string tabKey)
        {
            if (!this.Settings.TrackedStashTabs.Contains(tabKey) || !this.stash.Tabs.TryGetValue(tabKey, out var t))
            {
                return null;
            }

            return this.BuildPricedMap(StashTabDisplayName(tabKey, t), (DateTime.UtcNow - this.stash.StartUtc).TotalSeconds, this.StashTabDiff(t));
        }

        // Tracked tabs with data, priced for the session archive.
        private List<SessionMap> BuildStashSessionMaps()
        {
            var list = new List<SessionMap>();
            double seconds = (DateTime.UtcNow - this.stash.StartUtc).TotalSeconds;
            // stash.Tabs, not TrackedStashTabs: a toggle edits the tracked list BEFORE ResetSession archives.
            foreach (var kv in this.stash.Tabs.OrderBy(x => x.Value.Index))
            {
                if (kv.Value.Subs.Values.Any(x => x.HasBaseline))
                {
                    list.Add(this.BuildPricedMap(StashTabDisplayName(kv.Key, kv.Value), seconds, this.StashTabDiff(kv.Value)));
                }
            }

            return list;
        }

        // ── Overlay block ────────────────────────────────────────────────────────────────────────
        private static bool IsGameOrOverlayForeground() =>
            Core.Process.Foreground || Process.GetCurrentProcess().MainWindowHandle == GetForegroundWindow();

        // Signed amount honouring "Show prices only in Divine" (falls back to the primary unit until the rate is known).
        private string StashAmountText(double ex)
        {
            double rate = this.priceCache.DivineToExaltedRate;
            return this.Settings.ShowPricesInDivineOnly && rate > 0
                ? (ex / rate).ToString("+0.##;-0.##;0", System.Globalization.CultureInfo.CurrentCulture) + " div"
                : this.FormatPrimary(ex, "0.0", true, true);
        }

        private string StashRateText(double ex, double divRate, TimeSpan elapsed)
        {
            if (divRate <= 0 || elapsed.TotalSeconds < 60)
            {
                return "—";
            }

            return (ex / divRate / elapsed.TotalHours).ToString("+0.0;-0.0;0.0", System.Globalization.CultureInfo.CurrentCulture);
        }

        private void DrawStashBlock()
        {
            var tab = this.stashOpenTab;
            if (!this.Settings.ShowStashTracker || tab == null || this.stashFrame == IntPtr.Zero ||
                !IsGameOrOverlayForeground())
            {
                return;
            }

            // Unsupported tab: no block, unless it was ticked earlier (so it can be unticked).
            if (!this.openTabSupported && !this.Settings.TrackedStashTabs.Contains(tab.TabKey))
            {
                return;
            }

            if (!this.TryReadUiNode(this.stashFrame, out var el) || (el.Flags & UiIsVisibleMask) == 0)
            {
                return;
            }

            var size = this.ScaledSize(in el);
            if (!this.TryScreenPosition(in el, out var pos) || !(size.X > 1f && size.Y > 1f))
            {
                return;
            }

            ImGui.SetNextWindowPos(new System.Numerics.Vector2(pos.X + size.X - 12f, pos.Y + size.Y - 12f),
                ImGuiCond.Always, new System.Numerics.Vector2(1f, 1f));
            ImGui.SetNextWindowBgAlpha(Math.Clamp(this.Settings.BarOpacity, 0f, 1f));
            const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoNav |
                ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoMove |
                ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.AlwaysAutoResize;
            if (!ImGui.Begin("##loottracker_stash", flags))
            {
                ImGui.End();
                return;
            }

            ImGui.SetWindowFontScale(this.UiScaleFactor());

            var trackedKeys = this.Settings.TrackedStashTabs;
            bool tracked = trackedKeys.Contains(tab.TabKey);

            bool chk = tracked;
            if (ImGui.Checkbox(this.Loc.Label("lt.stash_track", "Track this tab", "LtStashTrack"), ref chk))
            {
                this.SetStashTabTracked(tab.TabKey, chk);
                tracked = chk;
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(this.L("lt.stash_hint", "Only currency and normal / quad tabs can be tracked (private and guild stash). Ticking or unticking starts a new session."));
            }

            // Tracked keys the open stash no longer has (renamed/moved) are excluded from "all tabs" (A10).
            var missing = new List<string>();
            var active = new List<StashTabState>();
            foreach (var k in trackedKeys)
            {
                // Only tabs of the open stash's kind (G:/P:) can be missing from it.
                bool sameKind = this.stashIsGuild.HasValue && k.StartsWith(this.stashIsGuild.Value ? "G:" : "P:", StringComparison.Ordinal);
                if (this.stashPresentKeys != null && sameKind && !this.stashPresentKeys.Contains(k))
                {
                    missing.Add(k);
                }
                else if (this.stash.Tabs.TryGetValue(k, out var ts))
                {
                    active.Add(ts);
                }
            }

            var now = DateTime.UtcNow;
            var elapsed = now - this.stash.StartUtc;
            double divRate = this.priceCache.DivineToExaltedRate;
            double allEx = 0;
            int stale = 0, late = 0;
            foreach (var ts in active)
            {
                allEx += this.StashTabProfitEx(ts);
                foreach (var sub in ts.Subs.Values)
                {
                    if (sub.LastSeenUtc < this.zoneEnterUtc) stale++;
                    if (sub.Late) late++;
                }
            }

            if (tracked && this.stash.Tabs.TryGetValue(tab.TabKey, out var cur))
            {
                double ex = this.StashTabProfitEx(cur);
                ImGui.TextColored(ex >= 0 ? GreenCol : RedCol,
                    this.LF("lt.stash_this_tab", "this tab: {0} · {1} div / h", this.StashAmountText(ex), this.StashRateText(ex, divRate, elapsed)));
                this.StashTooltip(ex, elapsed, stale, late);
            }

            if (active.Count > 0)
            {
                ImGui.TextColored(allEx >= 0 ? GreenCol : RedCol,
                    this.LF("lt.stash_all_tabs", "all tabs: {0} · {1} div / h", this.StashAmountText(allEx), this.StashRateText(allEx, divRate, elapsed)));
                this.StashTooltip(allEx, elapsed, stale, late);
            }

            for (int i = 0; i < missing.Count; i++)
            {
                ImGui.TextDisabled(this.LF("lt.stash_missing", "{0}: not found in this stash", StashTabDisplayName(missing[i], null)));
                ImGui.SameLine();
                if (ImGui.SmallButton(this.Loc.Label("lt.stash_untrack", "Untrack", $"LtStashUntrack{i}")))
                {
                    this.SetStashTabTracked(missing[i], false);
                    break;
                }
            }

            ImGui.End();
        }

        private void StashTooltip(double ex, TimeSpan elapsed, int stale, int late)
        {
            if (!ImGui.IsItemHovered())
            {
                return;
            }

            string text = this.StashAmountText(ex) + "\n" + FormatDuration(elapsed);
            if (stale > 0) text += "\n" + this.LF("lt.stash_stale", "{0} part(s) not opened in this zone — last known value", stale);
            if (late > 0) text += "\n" + this.LF("lt.stash_late", "{0} sub-stashes first seen late (earlier deposits not counted)", late);
            ImGui.SetTooltip(text);
        }
    }
}
