namespace LootTracker
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using ImGuiNET;
    using Newtonsoft.Json;

    // ── Persisted session-history model ──────────────────────────────────
    // One priced line of a map's net gains, snapshotted at session-save time (so a historical record
    // stays stable regardless of later price moves).
    public sealed class SessionLootLine
    {
        public string Label = string.Empty; // English display name (or art id fallback)
        public long Count;
        public double Ex;                    // total Exalted value of this line at save time (0 if unpriced)
        public bool Priced;
    }

    // A completed map within a saved session.
    public sealed class SessionMap
    {
        public string Name = string.Empty;
        public double ActiveSeconds;         // wall time spent inside the map
        public double ProfitEx;              // Σ line.Ex
        public List<SessionLootLine> Loot = new();
    }

    // A finished tracking session (everything between two "New session" presses).
    public sealed class SessionRecord
    {
        public DateTime StartUtc;
        public DateTime EndUtc;
        public double DivineRate;            // Divine→Exalted rate at save time (0 = unknown)
        public double ChaosRate;             // Exalted per 1 Chaos at save time (0 = unknown → shown in Exalted)
        public List<SessionMap> Maps = new();

        // Tracked stash tabs at archive time: one entry per tab (Name = tab name, ActiveSeconds = stash
        // session length, Loot = net diff vs the baseline). Empty for sessions without stash tracking.
        public List<SessionMap> StashTabs = new();

        // On-disk path, filled on load so the row can be deleted. Not serialized.
        [JsonIgnore]
        public string FilePath = string.Empty;

        public double TotalEx()
        {
            double s = 0;
            foreach (var m in this.Maps) s += m.ProfitEx;
            return s;
        }

        public double TotalActiveSeconds()
        {
            double s = 0;
            foreach (var m in this.Maps) s += m.ActiveSeconds;
            return s;
        }

        public double PerHourEx()
        {
            double h = this.TotalActiveSeconds() / 3600.0;
            return h > 0 ? this.TotalEx() / h : 0;
        }

        public double StashTotalEx()
        {
            double s = 0;
            foreach (var t in this.StashTabs) s += t.ProfitEx;
            return s;
        }

        // Stash rate uses wall time of the stash session (all tabs share it).
        public double StashPerHourEx()
        {
            double sec = this.StashTabs.Count > 0 ? this.StashTabs[0].ActiveSeconds : 0;
            return sec > 0 ? this.StashTotalEx() / (sec / 3600.0) : 0;
        }

        public double ToDivine(double ex) => this.DivineRate > 0 ? ex / this.DivineRate : 0;
    }

    // The live (in-progress) session, autosaved separately from the archived history so a GH close or a
    // game crash doesn't lose it. Holds the raw MapRun list (unpriced deltas) so pricing stays live on
    // restore — unlike SessionRecord, which snapshots prices at archive time.
    public sealed class ActiveSessionState
    {
        public DateTime StartUtc;
        public List<MapRun> Completed = new();
        public StashSessionState? Stash { get; set; }
    }

    public sealed partial class LootTrackerCore
    {
        private string SessionsDir => Path.Join(this.DllDirectory, "config", "sessions");
        private string ActiveSessionPathname => Path.Join(this.DllDirectory, "config", "active.json");
        private DateTime nextAutoSaveUtc = DateTime.MinValue;

        // Autosave the live session to active.json. Called on zone transitions, on a ~20s timer (to catch
        // mid-map loot), and on disable. The currently-active run gets its un-folded live leg + running
        // time baked into the saved copy, so a crash keeps progress up to the last autosave; the in-memory
        // state is untouched (active.json is a mirror, never read back during normal play). Best-effort.
        private void SaveActiveState()
        {
            try
            {
                if (this.completed.Count == 0 && !this.StashHasData())
                {
                    this.DeleteActiveState();
                    return;
                }

                var state = new ActiveSessionState { StartUtc = this.sessionStartUtc, Stash = this.stash };
                foreach (var r in this.completed)
                {
                    bool isActive = ReferenceEquals(r, this.current) && this.runStartUtc != null;
                    state.Completed.Add(new MapRun
                    {
                        Name = r.Name,
                        Hash = r.Hash,
                        AreaLevel = r.AreaLevel,
                        ActiveTime = isActive ? this.CurrentLiveTime() : r.ActiveTime,
                        Gained = new Dictionary<string, long>(isActive ? this.CurrentGainedLive() : r.Gained, StringComparer.Ordinal),
                        Kills = (int[])r.Kills.Clone(),
                    });
                }

                Directory.CreateDirectory(Path.GetDirectoryName(this.ActiveSessionPathname)!);
                File.WriteAllText(this.ActiveSessionPathname, JsonConvert.SerializeObject(state, Formatting.Indented));
            }
            catch
            {
                // best-effort; a failed autosave just means this tick isn't crash-protected.
            }
        }

        // Restore a live session from active.json (called on enable). Brings back the completed map list
        // (loot/time/kills) with the timer paused; re-entering a map resumes its run by hash and keeps
        // accumulating. No-op if there's nothing to restore.
        private void LoadActiveState()
        {
            try
            {
                if (!File.Exists(this.ActiveSessionPathname))
                {
                    return;
                }

                var state = JsonConvert.DeserializeObject<ActiveSessionState>(File.ReadAllText(this.ActiveSessionPathname));
                if (state == null)
                {
                    return;
                }

                bool hasMaps = state.Completed != null && state.Completed.Count > 0;
                bool hasStash = state.Stash != null && state.Stash.Tabs.Count > 0;
                if (!hasMaps && !hasStash)
                {
                    return;
                }

                // Stash state restores independently of the map list (StartUtc comes from the stash itself
                // when there are no maps; sessionStartUtc stays as OnEnable set it).
                if (hasStash)
                {
                    this.stash = state.Stash!;
                    if (this.stash.StartUtc == default) this.stash.StartUtc = DateTime.UtcNow;
                }

                if (!hasMaps)
                {
                    return;
                }

                this.completed.Clear();
                this.completed.AddRange(state.Completed!);
                this.sessionStartUtc = state.StartUtc == default ? DateTime.UtcNow : state.StartUtc;
                if (!hasStash) this.stash = new StashSessionState { StartUtc = this.sessionStartUtc };
                this.current = null;
                this.runStartUtc = null;
                this.baseline = null;
                this.baselinePending = false;
                this.prevSnapshot = null;
                this.lastProcessedZoneHash = string.Empty;
            }
            catch
            {
                // a corrupt autosave just means we start fresh.
            }
        }

        private void DeleteActiveState()
        {
            try
            {
                if (File.Exists(this.ActiveSessionPathname))
                {
                    File.Delete(this.ActiveSessionPathname);
                }
            }
            catch
            {
                // ignore
            }
        }

        // History-window state (transient, not persisted).
        private bool showSessionHistory;
        private List<SessionRecord>? sessionCache;
        private SessionRecord? detailSession;
        private SessionMap? lootMap;        // history loot view (priced snapshot at archive time)
        private MapRun? lootRun;            // active-session loot view (re-priced live each frame)
        private string? stashLootKey;       // active stash-tab loot view (TabKey; re-priced live each frame)

        // ── Persistence ──────────────────────────────────────────────────
        // Snapshot the session being ended (the completed runs, plus the in-progress one banked first)
        // and write it to its own json under config/sessions. No-op when nothing was run.
        private void SaveCurrentSession()
        {
            this.BankActiveTime(DateTime.UtcNow); // include the active run's still-running time
            if (this.completed.Count == 0 && !this.StashHasData())
            {
                return;
            }

            var rec = this.BuildSessionRecord(this.sessionStartUtc, DateTime.UtcNow);
            this.WriteSession(rec);
            this.TrimSessions();
        }

        // Price every completed run's net gains at the current rates and assemble the record.
        private SessionRecord BuildSessionRecord(DateTime startUtc, DateTime endUtc)
        {
            var rec = new SessionRecord
            {
                StartUtc = startUtc,
                EndUtc = endUtc,
                DivineRate = this.priceCache.DivineToExaltedRate,
                ChaosRate = this.priceCache.ChaosToExaltedRate,
            };

            foreach (var r in this.completed)
            {
                rec.Maps.Add(this.BuildSessionMap(r));
            }

            rec.StashTabs.AddRange(this.BuildStashSessionMaps());
            return rec;
        }

        // Price one run's net gains at the CURRENT rates into a SessionMap (loot lines sorted by value).
        // Shared by session archiving and the live "Active session" loot view in settings.
        private SessionMap BuildSessionMap(MapRun r) => this.BuildPricedMap(r.Name, r.ActiveTime.TotalSeconds, r.Gained);

        // Price a net-delta dictionary into a SessionMap (loot lines sorted by |value|). Maps and stash tabs.
        private SessionMap BuildPricedMap(string name, double seconds, Dictionary<string, long> gained)
        {
            var m = new SessionMap { Name = name, ActiveSeconds = seconds };
            double profit = 0;
            foreach (var kv in gained)
            {
                if (kv.Value == 0) continue;
                bool priced = this.TryPriceItem(kv.Key, out var unit, out var label);
                double ex = priced ? unit * kv.Value : 0;
                m.Loot.Add(new SessionLootLine { Label = label, Count = kv.Value, Ex = ex, Priced = priced });
                profit += ex;
            }

            m.Loot.Sort((a, b) => Math.Abs(b.Ex).CompareTo(Math.Abs(a.Ex)));
            m.ProfitEx = profit;
            return m;
        }

        private void WriteSession(SessionRecord rec)
        {
            try
            {
                Directory.CreateDirectory(this.SessionsDir);
                // Timestamp filename → lexical order == chronological order (used by the trim).
                var name = $"session_{rec.StartUtc:yyyyMMdd_HHmmss_fff}.json";
                File.WriteAllText(Path.Join(this.SessionsDir, name), JsonConvert.SerializeObject(rec, Formatting.Indented));
            }
            catch
            {
                // history is best-effort; a failed write just means this session isn't archived.
            }
        }

        // Drop the oldest session files past the keep-limit.
        private void TrimSessions()
        {
            try
            {
                if (!Directory.Exists(this.SessionsDir)) return;
                var files = Directory.GetFiles(this.SessionsDir, "session_*.json");
                int max = Math.Max(1, this.Settings.MaxSessions);
                if (files.Length <= max) return;
                Array.Sort(files, StringComparer.Ordinal); // oldest first
                for (int i = 0; i < files.Length - max; i++)
                {
                    File.Delete(files[i]);
                }
            }
            catch
            {
                // ignore
            }
        }

        // (Re)load all saved sessions from disk into the cache, newest first.
        private void LoadSessions()
        {
            var list = new List<SessionRecord>();
            try
            {
                if (Directory.Exists(this.SessionsDir))
                {
                    foreach (var path in Directory.GetFiles(this.SessionsDir, "session_*.json"))
                    {
                        try
                        {
                            var rec = JsonConvert.DeserializeObject<SessionRecord>(File.ReadAllText(path));
                            if (rec != null)
                            {
                                rec.FilePath = path;
                                list.Add(rec);
                            }
                        }
                        catch
                        {
                            // skip a corrupt file
                        }
                    }
                }
            }
            catch
            {
                // ignore
            }

            list.Sort((a, b) => b.StartUtc.CompareTo(a.StartUtc));
            this.sessionCache = list;
        }

        private void DeleteSession(SessionRecord rec)
        {
            try
            {
                if (!string.IsNullOrEmpty(rec.FilePath) && File.Exists(rec.FilePath))
                {
                    File.Delete(rec.FilePath);
                }
            }
            catch
            {
                // ignore
            }

            this.sessionCache?.Remove(rec);
            if (ReferenceEquals(this.detailSession, rec))
            {
                this.detailSession = null;
                this.lootMap = null;
            }
        }

        // ── History windows ──────────────────────────────────────────────
        // Top-level list of saved sessions: date · length · maps · total Divine · Divine/h, with
        // per-row Details / Delete. Opened from the plugin settings button.
        private void DrawSessionHistoryWindow()
        {
            if (!this.showSessionHistory)
            {
                return;
            }

            ImGui.SetNextWindowSize(new System.Numerics.Vector2(760, 380), ImGuiCond.FirstUseEver);
            bool open = true;
            if (ImGui.Begin(this.Loc.Title("lt.session_history", "Session history", "lt_session_history"), ref open))
            {
                if (ImGui.Button(this.L("lt.refresh", "Refresh")))
                {
                    this.LoadSessions();
                }

                ImGui.SameLine();
                ImGui.TextDisabled(this.LF("lt.sessions_summary", "{0} saved · keeping last {1}", this.sessionCache?.Count ?? 0, this.Settings.MaxSessions));

                if (ImGui.BeginTable("sessions_tbl", 7,
                        ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY))
                {
                    ImGui.TableSetupColumn(this.L("lt.col_date", "Date"));
                    ImGui.TableSetupColumn(this.L("lt.col_length", "Length"), ImGuiTableColumnFlags.WidthFixed, 70);
                    ImGui.TableSetupColumn(this.L("lt.col_maps", "Maps"), ImGuiTableColumnFlags.WidthFixed, 50);
                    ImGui.TableSetupColumn(this.L("lt.col_total_div", "Total div"), ImGuiTableColumnFlags.WidthFixed, 80);
                    ImGui.TableSetupColumn(this.L("lt.col_div_h", "Div/h"), ImGuiTableColumnFlags.WidthFixed, 70);
                    ImGui.TableSetupColumn(this.L("lt.col_stash_div", "Stash div"), ImGuiTableColumnFlags.WidthFixed, 80);
                    ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 150);
                    ImGui.TableHeadersRow();

                    SessionRecord? toDelete = null;
                    var cache = this.sessionCache;
                    if (cache != null)
                    {
                        for (int i = 0; i < cache.Count; i++)
                        {
                            var rec = cache[i];
                            ImGui.TableNextRow();
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted($"{rec.StartUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(FormatDuration(rec.EndUtc - rec.StartUtc));
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(rec.Maps.Count.ToString());
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(rec.DivineRate > 0 ? $"{rec.ToDivine(rec.TotalEx()):0.0}" : "—");
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(rec.DivineRate > 0 ? $"{rec.ToDivine(rec.PerHourEx()):0.0}" : "—");
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(rec.StashTabs.Count > 0 && rec.DivineRate > 0 ? $"{rec.ToDivine(rec.StashTotalEx()):0.0}" : "—");
                            ImGui.TableNextColumn();
                            if (ImGui.SmallButton($"{this.L("lt.details", "Details")}##s{i}"))
                            {
                                this.detailSession = rec;
                                this.lootMap = null;
                                this.stashLootKey = null;
                            }

                            ImGui.SameLine();
                            if (ImGui.SmallButton($"{this.L("lt.delete", "Delete")}##s{i}"))
                            {
                                toDelete = rec;
                            }
                        }
                    }

                    ImGui.EndTable();

                    if (toDelete != null)
                    {
                        this.DeleteSession(toDelete);
                    }
                }
            }

            ImGui.End();
            if (!open)
            {
                this.showSessionHistory = false;
            }
        }

        // One session in full: the six aggregates + the per-map table, each map openable for its loot.
        private void DrawSessionDetailWindow()
        {
            var rec = this.detailSession;
            if (rec == null)
            {
                return;
            }

            ImGui.SetNextWindowSize(new System.Numerics.Vector2(620, 420), ImGuiCond.FirstUseEver);
            bool open = true;
            if (ImGui.Begin($"{this.L("lt.session", "Session")} {rec.StartUtc.ToLocalTime():yyyy-MM-dd HH:mm}###session_detail", ref open))
            {
                int maps = rec.Maps.Count;
                double totalEx = rec.TotalEx();
                double activeS = rec.TotalActiveSeconds();
                var avgTime = maps > 0 ? TimeSpan.FromSeconds(activeS / maps) : TimeSpan.Zero;
                double avgEx = maps > 0 ? totalEx / maps : 0;
                string totalDiv = rec.DivineRate > 0 ? $"{rec.ToDivine(totalEx):0.0}" : "—";
                string hourDiv = rec.DivineRate > 0 ? $"{rec.ToDivine(rec.PerHourEx()):0.0}" : "—";

                // Divine-only display converts by the session's OWN saved rate (rec.DivineRate), never the
                // live rate — a two-week-old session keeps the value it had then.
                bool divHist = this.Settings.ShowPricesInDivineOnly && rec.DivineRate > 0;

                if (ImGui.BeginTabBar("##session_detail_tabs"))
                {

                if (ImGui.BeginTabItem(this.Loc.Title("lt.tab_personal", "Personal", "lt_tab_personal")))
                {
                ImGui.Text(this.LF("lt.duration", "Duration: {0}", FormatDuration(rec.EndUtc - rec.StartUtc)));
                ImGui.Text(this.LF("lt.maps_completed", "Maps completed: {0}", maps));
                ImGui.Text(this.LF("lt.avg_time_map", "AVG time in map: {0}", FormatDuration(avgTime)));
                ImGui.Text(divHist ? this.LF("lt.avg_profit_div", "AVG profit: {0:0.##} Div", rec.ToDivine(avgEx))
                    : rec.ChaosRate > 0 ? this.LF("lt.avg_profit_chaos", "AVG Profit: {0}", FormatPrimary(avgEx, rec.ChaosRate, "0", false, true))
                    : this.LF("lt.avg_profit_ex", "AVG profit: {0:0} Ex", avgEx));
                ImGui.Text(this.LF("lt.total_divine", "Total: {0} Divine", totalDiv));
                ImGui.Text(this.LF("lt.per_hour", "Per hour: {0} Divine / hour", hourDiv));
                ImGui.Separator();

                if (ImGui.BeginTable("detail_maps_tbl", 4,
                        ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY))
                {
                    ImGui.TableSetupColumn(this.L("lt.col_map", "Map"));
                    ImGui.TableSetupColumn(this.L("lt.col_time", "Time"), ImGuiTableColumnFlags.WidthFixed, 70);
                    ImGui.TableSetupColumn(this.L("lt.col_profit", "Profit"), ImGuiTableColumnFlags.WidthFixed, 90);
                    ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 70);
                    ImGui.TableHeadersRow();

                    for (int i = 0; i < rec.Maps.Count; i++)
                    {
                        var m = rec.Maps[i];
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(m.Name);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(FormatDuration(TimeSpan.FromSeconds(m.ActiveSeconds)));
                        ImGui.TableNextColumn();
                        ImGui.TextColored(m.ProfitEx >= 0 ? GreenCol : RedCol, divHist
                            ? $"{rec.ToDivine(m.ProfitEx):+0.##;-0.##;0} div"
                            : FormatPrimary(m.ProfitEx, rec.ChaosRate, "0.0", true, true));
                        ImGui.TableNextColumn();
                        if (ImGui.SmallButton($"{this.L("lt.loot", "Loot")}##m{i}"))
                        {
                            this.lootMap = m;
                            this.lootRun = null; // history view takes over from any active-session view
                            this.stashLootKey = null;
                        }
                    }

                    ImGui.EndTable();
                }

                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem(this.Loc.Title("lt.tab_stash", "Stash", "lt_tab_stash")))
                {
                    this.DrawHistoryStashTab(rec, divHist);
                    ImGui.EndTabItem();
                }

                ImGui.EndTabBar();
                }
            }

            ImGui.End();
            if (!open)
            {
                this.detailSession = null;
                this.lootMap = null;
            }
        }

        // What a single map dropped. Two sources share this window: a history map (priced snapshot,
        // converted by the saved session rate) and a live active-session run (re-priced every frame at
        // the current rate). lootRun takes priority when both happen to be set.
        private void DrawMapLootWindow()
        {
            SessionMap? m;
            double rate;
            double chaosRate;
            if (this.stashLootKey != null)
            {
                m = this.BuildStashTabMap(this.stashLootKey);
                rate = this.priceCache.DivineToExaltedRate; // live stash tab → current rate
                chaosRate = this.priceCache.ChaosToExaltedRate;
                if (m == null) this.stashLootKey = null;
            }
            else if (this.lootRun != null)
            {
                m = this.BuildSessionMap(this.lootRun);
                rate = this.priceCache.DivineToExaltedRate; // live run → current rate
                chaosRate = this.priceCache.ChaosToExaltedRate;
            }
            else
            {
                m = this.lootMap;
                rate = this.detailSession?.DivineRate ?? 0; // history → that session's saved rate
                chaosRate = this.detailSession?.ChaosRate ?? 0;
            }

            if (m == null)
            {
                return;
            }

            bool divHist = this.Settings.ShowPricesInDivineOnly && rate > 0;

            ImGui.SetNextWindowSize(new System.Numerics.Vector2(420, 360), ImGuiCond.FirstUseEver);
            bool open = true;
            if (ImGui.Begin($"{this.L("lt.loot", "Loot")} — {m.Name}###map_loot", ref open))
            {
                ImGui.TextColored(m.ProfitEx >= 0 ? GreenCol : RedCol, divHist
                    ? $"{m.ProfitEx / rate:+0.##;-0.##;0} div"
                    : FormatPrimary(m.ProfitEx, chaosRate, "0.0", true, true));
                ImGui.SameLine();
                ImGui.TextDisabled($"· {FormatDuration(TimeSpan.FromSeconds(m.ActiveSeconds))}");
                ImGui.Separator();

                if (ImGui.BeginTable("map_loot_tbl", 3,
                        ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY))
                {
                    ImGui.TableSetupColumn(this.L("lt.col_item", "Item"));
                    ImGui.TableSetupColumn(this.L("lt.col_count", "Count"), ImGuiTableColumnFlags.WidthFixed, 60);
                    ImGui.TableSetupColumn(this.L("lt.col_value", "Value"), ImGuiTableColumnFlags.WidthFixed, 90);
                    ImGui.TableHeadersRow();

                    foreach (var line in m.Loot)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(line.Label);
                        ImGui.TableNextColumn();
                        ImGui.TextColored(line.Count >= 0 ? GreenCol : RedCol, $"{line.Count:+0;-0}");
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(!line.Priced ? "—"
                            : divHist ? $"{line.Ex / rate:+0.##;-0.##;0} div"
                            : FormatPrimary(line.Ex, chaosRate, "0.0", true, true));
                    }

                    ImGui.EndTable();
                }
            }

            ImGui.End();
            if (!open)
            {
                this.lootMap = null;
                this.lootRun = null;
                this.stashLootKey = null;
            }
        }

        // Compact-style table of the current session's maps (newest first) for the plugin settings, with
        // a per-row Loot button that opens the same loot window history uses — re-priced live.
        private void DrawActiveSessionTable()
        {
            if (this.completed.Count == 0)
            {
                ImGui.TextDisabled(this.L("lt.no_maps", "No maps completed yet this session."));
                return;
            }

            var rate = this.priceCache.DivineToExaltedRate;
            bool div = this.Settings.ShowPricesInDivineOnly && rate > 0;

            if (ImGui.BeginTable("active_runs_tbl", 4,
                    ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY,
                    new System.Numerics.Vector2(0f, 200f)))
            {
                ImGui.TableSetupColumn(this.L("lt.col_map", "Map"));
                ImGui.TableSetupColumn(this.L("lt.col_time", "Time"), ImGuiTableColumnFlags.WidthFixed, 70);
                ImGui.TableSetupColumn(this.L("lt.col_profit", "Profit"), ImGuiTableColumnFlags.WidthFixed, 90);
                ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 60);
                ImGui.TableHeadersRow();

                MapRun? toOpen = null;
                for (int i = this.completed.Count - 1; i >= 0; i--)
                {
                    var r = this.completed[i];
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.Name);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(FormatDuration(r.ActiveTime));
                    ImGui.TableNextColumn();
                    double ex = this.ValueOf(r.Gained, out _, out _);
                    ImGui.TextColored(ex >= 0 ? GreenCol : RedCol, div
                        ? $"{ex / rate:+0.##;-0.##;0} div"
                        : this.FormatPrimary(ex, "0.0", true, true));
                    ImGui.TableNextColumn();
                    if (ImGui.SmallButton($"{this.L("lt.loot", "Loot")}##a{i}"))
                    {
                        toOpen = r;
                    }
                }

                ImGui.EndTable();

                if (toOpen != null)
                {
                    this.lootMap = null;
                    this.stashLootKey = null;
                    this.lootRun = toOpen;
                }
            }
        }

        // Stash part of a saved session: total + rate, then one row per tracked tab with its loot window.
        private void DrawHistoryStashTab(SessionRecord rec, bool divHist)
        {
            if (rec.StashTabs.Count == 0)
            {
                ImGui.TextDisabled(this.L("lt.no_stash_hist", "No stash tabs were tracked in this session."));
                return;
            }

            double total = rec.StashTotalEx();
            ImGui.Text(this.LF("lt.duration", "Duration: {0}", FormatDuration(TimeSpan.FromSeconds(rec.StashTabs[0].ActiveSeconds))));
            ImGui.Text(this.LF("lt.total_divine", "Total: {0} Divine", rec.DivineRate > 0 ? $"{rec.ToDivine(total):0.0}" : "—"));
            ImGui.Text(this.LF("lt.per_hour", "Per hour: {0} Divine / hour", rec.DivineRate > 0 ? $"{rec.ToDivine(rec.StashPerHourEx()):0.0}" : "—"));
            ImGui.Separator();

            if (ImGui.BeginTable("detail_stash_tbl", 3, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY))
            {
                ImGui.TableSetupColumn(this.L("lt.col_tab", "Tab"));
                ImGui.TableSetupColumn(this.L("lt.col_profit", "Profit"), ImGuiTableColumnFlags.WidthFixed, 90);
                ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 70);
                ImGui.TableHeadersRow();
                for (int i = 0; i < rec.StashTabs.Count; i++)
                {
                    var t = rec.StashTabs[i];
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(t.Name);
                    ImGui.TableNextColumn();
                    ImGui.TextColored(t.ProfitEx >= 0 ? GreenCol : RedCol, divHist
                        ? $"{rec.ToDivine(t.ProfitEx):+0.##;-0.##;0} div"
                        : FormatPrimary(t.ProfitEx, rec.ChaosRate, "0.0", true, true));
                    ImGui.TableNextColumn();
                    if (ImGui.SmallButton($"{this.L("lt.loot", "Loot")}##st{i}"))
                    {
                        this.lootMap = t;
                        this.lootRun = null;
                        this.stashLootKey = null;
                    }
                }

                ImGui.EndTable();
            }
        }

        // Live stash part of the active session (settings → Active session → Stash).
        private void DrawActiveStashTable()
        {
            var keys = this.Settings.TrackedStashTabs;
            if (keys.Count == 0)
            {
                ImGui.TextDisabled(this.L("lt.no_stash", "No stash tabs tracked. Tick \"Track this tab\" in the stash."));
                return;
            }

            var rate = this.priceCache.DivineToExaltedRate;
            bool div = this.Settings.ShowPricesInDivineOnly && rate > 0;
            var elapsed = DateTime.UtcNow - this.stash.StartUtc;
            double total = 0;
            foreach (var k in keys)
            {
                if (this.stash.Tabs.TryGetValue(k, out var ts)) total += this.StashTabProfitEx(ts);
            }

            ImGui.TextColored(total >= 0 ? GreenCol : RedCol, this.LF("lt.stash_all_tabs", "all tabs: {0} · {1} div / h",
                this.StashAmountText(total), this.StashRateText(total, rate, elapsed)));
            ImGui.SameLine();
            ImGui.TextDisabled($"· {FormatDuration(elapsed)}");

            if (ImGui.BeginTable("active_stash_tbl", 4,
                    ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY,
                    new System.Numerics.Vector2(0f, 200f)))
            {
                ImGui.TableSetupColumn(this.L("lt.col_tab", "Tab"));
                ImGui.TableSetupColumn(this.L("lt.col_profit", "Profit"), ImGuiTableColumnFlags.WidthFixed, 90);
                ImGui.TableSetupColumn(this.L("lt.col_div_h", "Div/h"), ImGuiTableColumnFlags.WidthFixed, 70);
                ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 60);
                ImGui.TableHeadersRow();
                int i = 0;
                foreach (var k in keys)
                {
                    i++;
                    this.stash.Tabs.TryGetValue(k, out var ts);
                    double ex = ts != null ? this.StashTabProfitEx(ts) : 0;
                    var parts = k.Split(':', 3);
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(parts.Length == 3 ? parts[2] : k);
                    ImGui.TableNextColumn();
                    ImGui.TextColored(ex >= 0 ? GreenCol : RedCol, div
                        ? $"{ex / rate:+0.##;-0.##;0} div"
                        : this.FormatPrimary(ex, "0.0", true, true));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(this.StashRateText(ex, rate, elapsed));
                    ImGui.TableNextColumn();
                    if (ts != null && ImGui.SmallButton($"{this.L("lt.loot", "Loot")}##sa{i}"))
                    {
                        this.lootMap = null;
                        this.lootRun = null;
                        this.stashLootKey = k;
                    }
                }

                ImGui.EndTable();
            }
        }
    }
}
