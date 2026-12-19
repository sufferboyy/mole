using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using static CounterStrikeSharp.API.Modules.Utils.ChatColors;

namespace Sleeper;

public sealed class SleeperEngine
{
    private readonly BasePlugin _host;
    private SleeperConfig _cfg;
    private SleeperBotAI _bots;

    private SleeperMode _mode = SleeperMode.Standard;
    private SleeperMode? _pendingMode;

    // End-of-match ruleset vote
    private const float ModeVoteSeconds = 12f;
    private bool _voteActive;
    private int _voteGen;
    private readonly Dictionary<int, SleeperMode> _modeVotes = new();

    // End-of-match map vote (runs after the victory screen)
    private const float MapVoteDelay = 9f;
    private const float MapVoteSeconds = 15f;
    private const int MapVoteChoices = 5;
    private bool _mapVoteActive;
    private int _mapVoteGen;
    private bool _mapChangeQueued;
    private readonly List<string> _mapVoteOptions = new();
    private readonly Dictionary<int, int> _mapVotes = new();

    private static readonly string[] DefaultMapPool =
    {
        "de_dust2", "de_mirage", "de_inferno", "de_nuke", "de_overpass",
        "de_ancient", "de_anubis", "de_vertigo", "de_train"
    };

    private CCSPlayerController _mole;
    private CCSPlayerController _gameMole;   // the sleeper for the whole game; survives deaths and rounds
    private CCSPlayerController _nextMole;
    private CCSPlayerController _decoy;
    private ulong _lastMoleId;
    private int _streak;
    private int _infections;
    private int _assignTries;
    private float _progress;
    private float _decoyProgress;
    private bool _defusing;
    private bool _decoyLocked;
    private bool _decoyBarActive;
    private float _lastTick;
    private bool _roundLive;
    private bool _sleeperDefused;
    private bool _roundEnded;
    private bool _bombDistributed;

    // Plant diagnostics: which slots hold a C4 the plugin re-created (fair distribution or steal)
    private readonly HashSet<int> _c4Recreated = new();
    private readonly Dictionary<int, float> _plantDiagAt = new();
    private int _ctScoreAtWin = -1;
    private int _sleeperCtBonus;
    private int _bonusGamePhase = -1;
    private int _roundGen;

    private bool _moleWonRound;
    private CCSPlayerController _maskedMole;
    private string _maskedMoleOriginalName;
    private readonly Dictionary<int, float> _duckCmdAt = new();

    private bool _decoySpawnedThisRound;
    private bool _rolesAssigned;
    private float _droneCooldownUntil;
    private float _meetCooldownUntil;
    private const float MeetCooldownSeconds = 120f;
    private const double MeetDecoyLeakChance = 0.20;
    private const int MatchMaxRounds = 3;
    private bool _sleeperRevealedThisMatch;
    private string _lastSleeperRealName;

    private float _jamCooldownUntil;
    private float _jamUntil;
    private readonly Dictionary<int, int> _suspectVotes = new();
    private CCSPlayerController _markedSuspect;

    // T spawn protection: Ts cannot damage each other for this long after buy time ends
    private const float TImmunitySeconds = 30f;
    private float _tImmuneUntil;

    // Glow on the suspected T, visible to Terrorists only
    private CDynamicProp _glowRelay;
    private CDynamicProp _glowProp;
    private int _glowSlot = -1;

    public SleeperMode Mode => _mode;
    public SleeperMode? PendingMode => _pendingMode;

    // Internal read-only surface for SleeperBotAI
    internal bool IsRoundLive => _roundLive;
    internal bool IsMoleWonRound => _moleWonRound;
    internal float CurrentTime => Server.CurrentTime;
    internal CCSPlayerController Mole => _mole;
    internal CCSPlayerController Decoy => _decoy;
    internal CCSPlayerController MarkedSuspect => _markedSuspect;
    internal bool IsMoleDefusing => _defusing;
    internal bool IsDecoyBarActive => _decoyBarActive;
    internal bool IsDecoyLocked => _decoyLocked;
    internal float DroneCooldownUntil => _droneCooldownUntil;
    internal float MeetCooldownUntil => _meetCooldownUntil;
    internal float JamCooldownUntil => _jamCooldownUntil;
    internal float JamUntil => _jamUntil;
    internal IReadOnlyDictionary<int, int> SuspectVotes => _suspectVotes;

    public SleeperEngine(BasePlugin host) => _host = host;

    public void Load()
    {
        _cfg = SleeperConfig.Load(_host.ModuleDirectory);
        _mode = (_cfg.Mode.Equals("infected", StringComparison.OrdinalIgnoreCase) || _cfg.Mode.Equals("infection", StringComparison.OrdinalIgnoreCase))
            ? SleeperMode.Infected
            : SleeperMode.Standard;

        _bots = new SleeperBotAI(_host, this, _cfg);

        ApplyNoTeamkillKick();
        ApplyMatchRules();

        // Diagnostic entity spawn logger for CopyExistingEntity crashes
        _host.RegisterListener<Listeners.OnEntitySpawned>(ent =>
        {
            if (ent == null || !ent.IsValid) return;
            var name = ent.DesignerName ?? "";
            if (name.StartsWith("weapon_") || name.Contains("c4") || name.Contains("projectile"))
            {
                try
                {
                    File.AppendAllText(
                        Path.Combine(_host.ModuleDirectory, "sleeper_entlog.txt"),
                        $"{DateTime.Now:HH:mm:ss.fff} SPAWN idx={ent.Index} name={name}\n");
                }
                catch { }
            }
        });

        // Human !meet lines are intercepted here so the raw command never echoes to chat
        _host.RegisterListener<Listeners.OnClientCommand>(OnClientCommand);

        _host.RegisterEventHandler<EventRoundStart>(OnRoundStart);
        _host.RegisterEventHandler<EventRoundFreezeEnd>(OnFreezeEnd);
        _host.RegisterEventHandler<EventBombPlanted>(OnBombPlanted);
        _host.RegisterEventHandler<EventBombDefused>(OnBombDefused);
        _host.RegisterEventHandler<EventBombExploded>(OnBombExploded);
        _host.RegisterEventHandler<EventPlayerHurt>(OnPlayerHurt);
        _host.RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath);
        _host.RegisterEventHandler<EventRoundEnd>(OnRoundEnd);
        _host.RegisterEventHandler<EventPlayerDisconnect>(OnDisconnect);
        _host.RegisterEventHandler<EventCsWinPanelRound>(OnWinPanel, HookMode.Pre);
        _host.RegisterEventHandler<EventRoundMvp>(OnRoundMvp, HookMode.Pre);
        _host.RegisterEventHandler<EventCsWinPanelMatch>(OnMatchEnd);

        _host.AddCommand("help", "Displays all Chat Commands and their functions.", CmdHelp);
        _host.AddCommand("whoami", "Check your role.", CmdWhoAmI);
        _host.AddCommand("drone", "CT drone scan for sleeper and decoy locations without revealing who is who (30s team cooldown).", CmdDrone);
        _host.AddCommand("jam", "T signal jammer to block CT meet and drone (30s team cooldown).", CmdJam);
        _host.AddCommand("sus", "Vote a Terrorist as suspect to lift FF penalties. !sus <name>", CmdSuspect);
        _host.AddCommand("mode", "Show or set the ruleset (Admin). !mode infection", CmdMode);
        _host.AddCommand("vote", "Vote on the next match's ruleset. !vote standard | !vote infection", CmdVote);
        _host.AddCommand("mapvote", "Vote for the next map after the match ends. !mapvote <number>", CmdMapVote);
        _host.AddCommand("forcemode", "Force the ruleset (Admin). !forcemode standard | infection", CmdForceMode);

        VirtualFunctions.CBaseEntity_TakeDamageOldFunc.Hook(OnTakeDamagePre, HookMode.Pre);

        // Keep every player's name visible across both teams
        Server.ExecuteCommand("mp_radar_showall 1");
        _host.AddTimer(0.2f, ForceNamesVisible, TimerFlags.REPEAT);
    }

    // Call from the plugin's Unload so a hot reload does not stack hooks or leave glow entities behind
    public void Unload()
    {
        try { VirtualFunctions.CBaseEntity_TakeDamageOldFunc.Unhook(OnTakeDamagePre, HookMode.Pre); } catch { }
        try { _host.RemoveListener<Listeners.OnClientCommand>(OnClientCommand); } catch { }
        RemoveSuspectGlow();
    }

    // ---------- cross-team name visibility ----------

    // Marks every live pawn as spotted each tick so overhead names (and radar dots) show for both teams.
    private void ForceNamesVisible()
    {
        foreach (var p in Utilities.GetPlayers())
        {
            if (p == null || !p.IsValid) continue;
            var pawn = P(p);
            if (pawn == null || !pawn.IsValid || pawn.Health <= 0) continue;

            try
            {
                var spotted = pawn.EntitySpottedState;
                if (spotted != null && !spotted.Spotted)
                {
                    spotted.Spotted = true;
                    Dirty(pawn, "CBaseEntity", "m_entitySpottedState");
                }
            }
            catch { }
        }
    }

    // ---------- match length ----------

    // 3 rounds, no halftime (the sleeper stays on T all game), no overtime.
    // Re-applied every round because the gamemode config reloads on map change.
    private static void ApplyMatchRules()
    {
        Server.ExecuteCommand($"mp_maxrounds {MatchMaxRounds}");
        Server.ExecuteCommand("mp_halftime 0");
        Server.ExecuteCommand("mp_overtime_enable 0");
        Server.ExecuteCommand("mp_match_can_clinch 1");
    }

    // ---------- T spawn protection ----------

    // Blocks T-on-T damage until the protection window closes, so the sleeper cannot wipe the team early.
    // Self damage and damage from CTs are untouched.
    private HookResult OnTakeDamagePre(DynamicHook hook)
    {
        try
        {
            if (!_roundLive || Server.CurrentTime >= _tImmuneUntil) return HookResult.Continue;

            var victimEnt = hook.GetParam<CEntityInstance>(0);
            var info = hook.GetParam<CTakeDamageInfo>(1);
            var attackerEnt = info?.Attacker.Value;
            if (victimEnt == null || attackerEnt == null) return HookResult.Continue;
            if (victimEnt.DesignerName != "player" || attackerEnt.DesignerName != "player") return HookResult.Continue;

            var victim = new CCSPlayerPawn(victimEnt.Handle);
            var attacker = new CCSPlayerPawn(attackerEnt.Handle);
            if (victim.Index == attacker.Index) return HookResult.Continue;

            if (victim.TeamNum == 2 && attacker.TeamNum == 2) return HookResult.Handled;
        }
        catch { }
        return HookResult.Continue;
    }

    // ---------- suspect glow ----------

    private void RemoveSuspectGlow()
    {
        try { if (_glowProp != null && _glowProp.IsValid) _glowProp.Remove(); } catch { }
        try { if (_glowRelay != null && _glowRelay.IsValid) _glowRelay.Remove(); } catch { }
        _glowProp = null;
        _glowRelay = null;
        _glowSlot = -1;
    }

    // Outlines the majority-suspected T through walls. GlowTeam = 2 means only Terrorists see it.
    private void RefreshSuspectGlow()
    {
        try
        {
            var target = _markedSuspect;
            if (!_roundLive || target == null || !target.IsValid || target.TeamNum != 2 || !Alive(target))
            {
                RemoveSuspectGlow();
                return;
            }

            if (_glowSlot == target.Slot && _glowProp != null && _glowProp.IsValid) return;
            RemoveSuspectGlow();

            var pawn = P(target);
            if (pawn == null || !pawn.IsValid) return;

            string model = pawn.CBodyComponent?.SceneNode?.GetSkeletonInstance()?.ModelState?.ModelName;
            if (string.IsNullOrEmpty(model)) return;

            var relay = Utilities.CreateEntityByName<CDynamicProp>("prop_dynamic");
            var prop = Utilities.CreateEntityByName<CDynamicProp>("prop_dynamic");
            if (relay == null || prop == null) return;

            relay.Spawnflags = 256u;
            relay.RenderMode = RenderMode_t.kRenderNone;
            relay.SetModel(model);
            relay.DispatchSpawn();
            relay.AcceptInput("FollowEntity", pawn, relay, "!activator");

            prop.Spawnflags = 256u;
            prop.Render = System.Drawing.Color.FromArgb(1, 255, 255, 255);
            prop.SetModel(model);
            prop.DispatchSpawn();
            prop.Glow.GlowColorOverride = System.Drawing.Color.FromArgb(255, 255, 40, 40);
            prop.Glow.GlowRange = 5000;
            prop.Glow.GlowTeam = 2;
            prop.Glow.GlowType = 3;
            prop.AcceptInput("FollowEntity", relay, prop, "!activator");

            _glowRelay = relay;
            _glowProp = prop;
            _glowSlot = target.Slot;
        }
        catch (Exception ex)
        {
            Log($"suspect glow FAILED: {ex.GetType().Name}: {ex.Message}");
            RemoveSuspectGlow();
        }
    }

    // ---------- no teamkill kicks ----------

    private static void ApplyNoTeamkillKick()
    {
        Server.ExecuteCommand("mp_autokick 0");
        Server.ExecuteCommand("mp_td_dmgtokick 999999");
        Server.ExecuteCommand("mp_td_dmgtowarn 999999");
        Server.ExecuteCommand("mp_td_spawndmgthreshold 999999");
    }

    // ---------- mode ----------

    public void QueueMode(SleeperMode mode)
    {
        _pendingMode = mode;
        Server.PrintToChatAll($" {Green}[Game]{Default} Ruleset queued: {Yellow}{ModeLabel(mode)}{Default}. Applies next round.");
    }

    private void CmdMode(CCSPlayerController p, CommandInfo info)
    {
        var arg = info.ArgCount > 1 ? info.GetArg(1).ToLowerInvariant() : null;

        if (arg == null)
        {
            var suffix = _pendingMode.HasValue
                ? $" (queued: {ModeLabel(_pendingMode.Value)})"
                : "";
            info.ReplyToCommand($"Current ruleset: {ModeLabel(_mode)}{suffix}");
            return;
        }

        if (p != null && !AdminManager.PlayerHasPermissions(p, "@css/generic"))
        {
            info.ReplyToCommand("You do not have permission to change the ruleset.");
            return;
        }

        if (!TryParseMode(arg, out var target))
        {
            info.ReplyToCommand("Unknown ruleset. Use standard or infection.");
            return;
        }

        if (target == _mode && _pendingMode == null)
        {
            info.ReplyToCommand("Already on that ruleset.");
            return;
        }

        _pendingMode = target;
        Server.PrintToChatAll($" {Green}[Game]{Default} Ruleset queued: {Yellow}{ModeLabel(target)}{Default}. Applies next round.");
    }

    // ---------- end-of-match vote / admin force ----------

    private static string ModeLabel(SleeperMode m) => m == SleeperMode.Infected ? "infection" : "standard";

    private static bool TryParseMode(string arg, out SleeperMode mode)
    {
        mode = SleeperMode.Standard;
        switch (arg?.Trim().ToLowerInvariant())
        {
            case "standard": case "regular": case "1": mode = SleeperMode.Standard; return true;
            case "infection": case "infected": case "2": mode = SleeperMode.Infected; return true;
            default: return false;
        }
    }

    private static List<CCSPlayerController> HumanPlayers() =>
        Utilities.GetPlayers().Where(x => x != null && x.IsValid && !x.IsBot).ToList();

    private HookResult OnMatchEnd(EventCsWinPanelMatch e, GameEventInfo info)
    {
        TryRevealSleeperAtMatchEnd(force: true);
        _gameMole = null;
        StartModeVote();
        ScheduleMapVote();
        return HookResult.Continue;
    }

    private void StartModeVote()
    {
        if (_voteActive) return;
        _voteActive = true;
        _modeVotes.Clear();
        int gen = ++_voteGen;

        Server.PrintToChatAll($" {Green}[Game]{Default} Vote for the next match's ruleset: {Yellow}!vote standard{Default} or {Yellow}!vote infection{Default} ({ModeVoteSeconds:0}s).");
        _host.AddTimer(ModeVoteSeconds, () => FinishModeVote(gen, null));
    }

    private void CancelModeVote()
    {
        _voteActive = false;
        _voteGen++;
        _modeVotes.Clear();
    }

    private void FinishModeVote(int gen, SleeperMode? forced)
    {
        if (!_voteActive || gen != _voteGen) return;
        _voteActive = false;
        _voteGen++;

        int regular = _modeVotes.Values.Count(v => v == SleeperMode.Standard);
        int infected = _modeVotes.Values.Count(v => v == SleeperMode.Infected);
        _modeVotes.Clear();

        SleeperMode winner;
        string how;
        if (forced.HasValue) { winner = forced.Value; how = "forced by an admin"; }
        else if (regular == infected)
        {
            winner = _pendingMode ?? _mode;
            how = regular == 0 ? "no votes, keeping current ruleset" : $"tie {regular}-{infected}, keeping current ruleset";
        }
        else
        {
            winner = infected > regular ? SleeperMode.Infected : SleeperMode.Standard;
            how = $"standard {regular} - infection {infected}";
        }

        SetNextMatchMode(winner);
        Server.PrintToChatAll($" {Green}[Game]{Default} Next match: {Yellow}{ModeLabel(winner)}{Default} ({how}).");
    }

    // Queues the ruleset and persists it so it survives the map change.
    private void SetNextMatchMode(SleeperMode mode)
    {
        _pendingMode = mode == _mode ? null : mode;
        _cfg.ApplyModePreset(mode);
        SleeperConfig.Save(_host.ModuleDirectory, _cfg);
    }

    private void CmdVote(CCSPlayerController p, CommandInfo info)
    {
        if (p == null || !p.IsValid) { info.ReplyToCommand("This command is in-game only."); return; }
        if (!_voteActive) { info.ReplyToCommand("No ruleset vote is running. It opens when the match ends."); return; }

        if (info.ArgCount < 2 || !TryParseMode(info.GetArg(1), out var choice))
        {
            info.ReplyToCommand("Usage: !vote standard | !vote infection");
            return;
        }

        _modeVotes[p.Slot] = choice;
        int regular = _modeVotes.Values.Count(v => v == SleeperMode.Standard);
        int infected = _modeVotes.Values.Count(v => v == SleeperMode.Infected);
        p.PrintToChat($" {Green}[Game]{Default} You voted {Yellow}{ModeLabel(choice)}{Default}. (standard {regular} - infection {infected})");

        // Everyone has voted: no need to wait out the timer
        var humans = HumanPlayers();
        if (humans.Count > 0 && humans.All(h => _modeVotes.ContainsKey(h.Slot)))
            FinishModeVote(_voteGen, null);
    }

    // ---------- end-of-match map vote ----------

    // Reads the pool from mapvote.txt next to the plugin, creating it with defaults on first run.
    private List<string> LoadMapPool()
    {
        string path = Path.Combine(_host.ModuleDirectory, "mapvote.txt");
        var maps = new List<string>();

        try
        {
            if (File.Exists(path))
            {
                foreach (var raw in File.ReadAllLines(path))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;
                    maps.Add(line);
                }
            }
            else
            {
                maps.AddRange(DefaultMapPool);
                try { File.WriteAllLines(path, DefaultMapPool); } catch { }
            }
        }
        catch { }

        if (maps.Count == 0) maps.AddRange(DefaultMapPool);

        string current = "";
        try { current = Server.MapName ?? ""; } catch { }
        maps = maps
            .Where(m => !string.Equals(m, current, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (maps.Count == 0)
            maps.AddRange(DefaultMapPool.Where(m => !string.Equals(m, current, StringComparison.OrdinalIgnoreCase)));

        return maps;
    }

    // Waits out the victory screen before opening the map vote.
    private void ScheduleMapVote()
    {
        if (_mapChangeQueued) return;
        int gen = ++_mapVoteGen;
        _host.AddTimer(MapVoteDelay, () =>
        {
            if (gen != _mapVoteGen) return;
            StartMapVote(gen);
        });
    }

    private void StartMapVote(int gen)
    {
        if (gen != _mapVoteGen || _mapChangeQueued) return;

        var pool = LoadMapPool().OrderBy(_ => Random.Shared.Next()).Take(MapVoteChoices).ToList();
        if (pool.Count == 0) return;

        _mapVoteOptions.Clear();
        _mapVoteOptions.AddRange(pool);
        _mapVotes.Clear();
        _mapVoteActive = true;

        Server.PrintToChatAll($" {Green}[Game]{Default} Vote for the next map: {Yellow}!mapvote <number>{Default} ({MapVoteSeconds:0}s).");
        for (int i = 0; i < _mapVoteOptions.Count; i++)
            Server.PrintToChatAll($" {Yellow}{i + 1}.{Default} {_mapVoteOptions[i]}");

        _host.AddTimer(MapVoteSeconds, () => FinishMapVote(gen));
    }

    private void FinishMapVote(int gen)
    {
        if (gen != _mapVoteGen || !_mapVoteActive) return;
        _mapVoteActive = false;

        string winner = null;
        if (_mapVotes.Count > 0)
        {
            var top = _mapVotes
                .GroupBy(kv => kv.Value)
                .Select(g => new { Index = g.Key, Count = g.Count() })
                .OrderByDescending(x => x.Count)
                .ThenBy(_ => Random.Shared.Next())
                .FirstOrDefault();

            if (top != null && top.Index >= 0 && top.Index < _mapVoteOptions.Count)
                winner = _mapVoteOptions[top.Index];
        }

        if (winner == null && _mapVoteOptions.Count > 0)
            winner = _mapVoteOptions[Random.Shared.Next(_mapVoteOptions.Count)];

        if (string.IsNullOrWhiteSpace(winner)) return;

        _mapChangeQueued = true;
        _mapVoteOptions.Clear();
        _mapVotes.Clear();

        Server.PrintToChatAll($" {Green}[Game]{Default} Next map: {Yellow}{winner}{Default}. Changing map...");
        _host.AddTimer(3f, () =>
        {
            try { Server.ExecuteCommand($"changelevel {winner}"); } catch { }
        });
    }

    private void CmdMapVote(CCSPlayerController p, CommandInfo info)
    {
        if (p == null || !p.IsValid) { info.ReplyToCommand("This command is in-game only."); return; }
        if (!_mapVoteActive || _mapVoteOptions.Count == 0)
        {
            p.PrintToChat($" {Green}[Game]{Default} No map vote is running. It opens after the victory screen.");
            return;
        }

        if (info.ArgCount < 2 || !int.TryParse(info.ArgString.Trim(), out int n) || n < 1 || n > _mapVoteOptions.Count)
        {
            p.PrintToChat($" {Green}[Game]{Default} Usage: !mapvote <1-{_mapVoteOptions.Count}>");
            return;
        }

        _mapVotes[p.Slot] = n - 1;
        p.PrintToChat($" {Green}[Game]{Default} You voted {Yellow}{_mapVoteOptions[n - 1]}{Default}.");

        var humans = HumanPlayers();
        if (humans.Count > 0 && humans.All(h => _mapVotes.ContainsKey(h.Slot)))
            FinishMapVote(_mapVoteGen);
    }

    private void CmdForceMode(CCSPlayerController p, CommandInfo info)
    {
        if (p != null && !AdminManager.PlayerHasPermissions(p, "@css/generic"))
        {
            info.ReplyToCommand("You do not have permission to force the ruleset.");
            return;
        }

        if (info.ArgCount < 2 || !TryParseMode(info.GetArg(1), out var target))
        {
            info.ReplyToCommand("Usage: !forcemode standard | !forcemode infection");
            return;
        }

        if (_voteActive)
        {
            // Overrides the running vote
            FinishModeVote(_voteGen, target);
            return;
        }

        if (target == _mode && _pendingMode == null)
        {
            info.ReplyToCommand("Already on that ruleset.");
            return;
        }

        _pendingMode = target;
        _cfg.ApplyModePreset(target);
        SleeperConfig.Save(_host.ModuleDirectory, _cfg);
        Server.PrintToChatAll($" {Green}[Game]{Default} An admin forced the ruleset: {Yellow}{ModeLabel(target)}{Default}. Applies next round.");
    }

    // ---------- round flow ----------

    private HookResult OnRoundStart(EventRoundStart e, GameEventInfo info)
    {
        ApplyNoTeamkillKick();
        ApplyMatchRules();
        RestoreMaskedMoleName();
        CancelModeVote();

        // A fresh round means no map vote can still be pending
        _mapVoteActive = false;
        _mapVoteGen++;
        _mapChangeQueued = false;
        _mapVoteOptions.Clear();
        _mapVotes.Clear();

        var rules = Utilities.GetGameRules();
        int currentPhase = rules?.GamePhase ?? 2;
        bool isNewMatch = rules == null || rules.WarmupPeriod || rules.TotalRoundsPlayed == 0;
        if (isNewMatch || currentPhase != _bonusGamePhase)
        {
            _sleeperCtBonus = 0;
            _bonusGamePhase = currentPhase;
        }

        // Clear stale bomb flags left by a prior Sleeper defusal/round end so round 2+ planting never aborts
        if (rules != null)
        {
            try { rules.BombPlanted = false; } catch { }
            try { rules.BombDefused = false; } catch { }
        }

        // Clear any leftover defuser/lock flags on player pawns
        foreach (var pl in Utilities.GetPlayers().Where(x => x != null && x.IsValid))
            ResetPawnPlantDefuseState(P(pl));

        if (_pendingMode.HasValue && _pendingMode.Value != _mode)
        {
            _mode = _pendingMode.Value;
            _cfg.ApplyModePreset(_mode);
            SleeperConfig.Save(_host.ModuleDirectory, _cfg);
            _pendingMode = null;
            Server.PrintToChatAll($" {Green}[Game]{Default} Ruleset is now {Yellow}{ModeLabel(_mode)}{Default}.");
        }

        _roundGen++;
        _mole = null; _decoy = null; _decoySpawnedThisRound = false;
        _progress = 0; _decoyProgress = 0;
        _defusing = false; _decoyLocked = false; _decoyBarActive = false;
        _sleeperDefused = false;
        _roundEnded = false;
        _bombDistributed = false;
        _c4Recreated.Clear();
        _ctScoreAtWin = -1;
        _moleWonRound = false;
        _winPanelHtml = null;
        _rolesAssigned = false;
        _droneCooldownUntil = 0f;
        _meetCooldownUntil = 0f;
        _jamCooldownUntil = 0f;
        _jamUntil = 0f;
        _suspectVotes.Clear();
        _markedSuspect = null;
        RemoveSuspectGlow();
        _infections = 0; _assignTries = 0; _roundLive = true;

        // New game (round counter back at 0, or warmup): the sleeper gets re-rolled
        if (isNewMatch)
        {
            _gameMole = null;
            _sleeperRevealedThisMatch = false;
            _lastSleeperRealName = null;
        }

        // Ts are protected from each other from round start until 30s after buy time ends
        _tImmuneUntil = (rules?.WarmupPeriod ?? false) ? 0f : float.MaxValue;

        _bots?.OnRoundStart(rules?.WarmupPeriod ?? false);

        // Give C4 fairly across all alive Ts (bots included) right after round start spawns settle
        _host.AddTimer(0.35f, DistributeBombFairly);
        _host.AddTimer(_cfg.RevealDelay, AssignRoles);
        if (_mode == SleeperMode.Infected && _cfg.IntelEnabled)
            _host.AddTimer(_cfg.RevealDelay + _cfg.IntelDelay, SendIntel);

        return HookResult.Continue;
    }

    private HookResult OnFreezeEnd(EventRoundFreezeEnd e, GameEventInfo info)
    {
        if (!_bombDistributed) DistributeBombFairly();
        _bots?.OnFreezeEnd();

        var feRules = Utilities.GetGameRules();
        if (feRules == null || !feRules.WarmupPeriod)
        {
            _tImmuneUntil = Server.CurrentTime + TImmunitySeconds;
            foreach (var t in Utilities.GetPlayers().Where(x => x != null && x.IsValid && !x.IsBot && x.TeamNum == 2))
                t.PrintToChat($" {Green}[Game]{Default} Spawn protection: Terrorists cannot damage each other for {TImmunitySeconds:0}s.");
        }
        _host.AddTimer(_cfg.RevealDelay, AssignRoles);
        return HookResult.Continue;
    }

    private HookResult OnBombPlanted(EventBombPlanted e, GameEventInfo info)
    {
        _bots?.OnBombPlanted();
        return HookResult.Continue;
    }

    // Allows bots to spawn with the bomb at the same fair rate as human players
    private void DistributeBombFairly()
    {
        if (!_roundLive || _bombDistributed) return;

        var rules = Utilities.GetGameRules();
        if (rules != null && rules.WarmupPeriod) return;

        var aliveTs = Utilities.GetPlayers()
            .Where(p => p != null && p.IsValid && p.TeamNum == 2 && Alive(p))
            .ToList();
        if (aliveTs.Count == 0) return;

        CCSPlayerController currentCarrier = null;
        CBasePlayerWeapon currentC4 = null;

        foreach (var t in aliveTs)
        {
            var found = FindC4OnPlayer(t);
            if (found != null)
            {
                currentCarrier = t;
                currentC4 = found;
                break;
            }
        }

        if (currentC4 == null || currentCarrier == null) return;

        _bombDistributed = true;

        var target = aliveTs[Random.Shared.Next(aliveTs.Count)];
        if (target.Slot == currentCarrier.Slot) return;

        TransferBombCleanly(currentCarrier, target, currentC4, stolen: false);
    }

    private void AssignRoles()
    {
        if (!_roundLive || _mole != null) return;

        var ts = Utilities.GetPlayers()
            .Where(p => p != null && p.IsValid && p.TeamNum == 2 && (_cfg.AllowBots || !p.IsBot))
            .ToList();

        if (ts.Count == 0)
        {
            if (++_assignTries <= 8) _host.AddTimer(1.0f, AssignRoles);
            return;
        }
        _assignTries = 0;

        // The sleeper is picked once per game and keeps the role through deaths and rounds.
        // A new one is only picked at game start, or if the old one left or changed team.
        CCSPlayerController persistent = null;
        if (_gameMole != null && _gameMole.IsValid)
            persistent = ts.FirstOrDefault(p => p.Slot == _gameMole.Slot);

        if (persistent != null)
        {
            _mole = persistent;
        }
        else
        {
            _streak = 0;
            var pool = ts.Count > 1 ? ts.Where(p => p.SteamID != _lastMoleId || p.IsBot).ToList() : ts;
            if (pool.Count == 0) pool = ts;
            _mole = pool[Random.Shared.Next(pool.Count)];
            _gameMole = _mole;
            _lastMoleId = _mole.SteamID;
        }

        RecordRealSleeperName(_mole);

        if (!_mole.IsBot)
        {
            _mole.PrintToChat($" {Green}[Game]{Default} You are the {Red}SLEEPER{Default}. Hold {Yellow}E{Default} on the bomb.");
            if (_streak > 0)
                _mole.PrintToChat($" {Green}[Game]{Default} You survived. Streak: {_streak}.");
        }

        var decoyPool = ts.Where(p => p.Slot != _mole.Slot).ToList();
        if (_cfg.DecoyEnabled && decoyPool.Count > 0 && Random.Shared.NextDouble() <= _cfg.DecoyChance)
        {
            _decoy = decoyPool[Random.Shared.Next(decoyPool.Count)];
            _decoySpawnedThisRound = true;
            if (!_decoy.IsBot)
            {
                _decoy.PrintToChat($" {Orange}[Game]{Default} You are the {Orange}DECOY{Default}. " +
                                   $"Hold {Yellow}E{Default} on the bomb for {_cfg.DecoyCap:0}s — it looks identical but never finishes.");
            }
        }

        _rolesAssigned = true;
        _bots?.OnRolesAssigned(_mole, _decoy);
    }

    // ---------- bomb stealing (Sleeper mechanic) ----------

    internal bool StealBombFromCarrier(CCSPlayerController carrier, CCSPlayerController sleeper)
    {
        if (carrier == null || !carrier.IsValid || !Alive(carrier) || carrier.TeamNum != 2) return false;
        if (sleeper == null || !sleeper.IsValid || !Alive(sleeper) || sleeper.TeamNum != 2) return false;
        if (carrier.Slot == sleeper.Slot) return false;

        var c4 = FindC4OnPlayer(carrier);
        if (c4 == null) return false;

        var carrierPawn = P(carrier);
        var pos = carrierPawn?.AbsOrigin != null
            ? new Vector(carrierPawn.AbsOrigin.X, carrierPawn.AbsOrigin.Y, carrierPawn.AbsOrigin.Z)
            : null;

        bool ok = TransferBombCleanly(carrier, sleeper, c4, stolen: true);
        if (ok)
        {
            if (!sleeper.IsBot)
                sleeper.PrintToChat($" {Green}[Game]{Default} You lifted the bomb off {Yellow}{carrier.PlayerName}{Default}'s back.");
            _bots?.OnBombStolen(carrier, sleeper, pos);
        }
        return ok;
    }

    private bool TransferBombCleanly(CCSPlayerController carrier, CCSPlayerController recipient, CBasePlayerWeapon c4, bool stolen)
    {
        try
        {
            ResetC4EntityState(c4);

            // Switch carrier off C4 first so RemoveItemByDesignerName doesn't leave a dangling active weapon
            var cp = P(carrier);
            var active = cp?.WeaponServices?.ActiveWeapon?.Value;
            if (active != null && active.IsValid && string.Equals(active.DesignerName, "weapon_c4", StringComparison.OrdinalIgnoreCase))
            {
                try { carrier.ExecuteClientCommand("slot3"); } catch { }
            }

            int carrierSlot = carrier.Slot;
            int targetSlot = recipient.Slot;
            carrier.RemoveItemByDesignerName("weapon_c4");
            _c4Recreated.Add(targetSlot);

            Server.NextFrame(() =>
            {
                if (!_roundLive) return;

                // Ensure no ghost C4 remains on the old carrier
                var oldC = Utilities.GetPlayers().FirstOrDefault(p => p != null && p.IsValid && p.Slot == carrierSlot);
                if (oldC != null)
                {
                    var leftover = FindC4OnPlayer(oldC);
                    if (leftover != null)
                    {
                        try { leftover.Remove(); } catch { }
                    }
                }

                var t = Utilities.GetPlayers().FirstOrDefault(p => p != null && p.IsValid && p.Slot == targetSlot && p.TeamNum == 2 && Alive(p));
                if (t == null) return;

                ResetPawnPlantDefuseState(P(t));
                if (FindC4OnPlayer(t) == null)
                    t.GiveNamedItem("weapon_c4");

                // Reset CC4 arming flags after spawn settles on the following frame
                Server.NextFrame(() =>
                {
                    if (!_roundLive) return;
                    var t2 = Utilities.GetPlayers().FirstOrDefault(p => p != null && p.IsValid && p.Slot == targetSlot && p.TeamNum == 2 && Alive(p));
                    if (t2 == null) return;
                    ResetPawnPlantDefuseState(P(t2));
                    var newC4 = FindC4OnPlayer(t2);
                    if (newC4 != null) ResetC4EntityState(newC4);
                });
            });

            Log(stolen ? "C4 cleanly stolen from carrier" : "Bomb fairly assigned on spawn");
            return true;
        }
        catch (Exception ex)
        {
            Log($"TransferBombCleanly FAILED: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static CBasePlayerWeapon FindC4OnPlayer(CCSPlayerController p)
    {
        var weapons = P(p)?.WeaponServices?.MyWeapons;
        if (weapons == null) return null;
        foreach (var handle in weapons)
        {
            var w = handle?.Value;
            if (w != null && w.IsValid && string.Equals(w.DesignerName, "weapon_c4", StringComparison.OrdinalIgnoreCase))
                return w;
        }
        return null;
    }

    private static int CountC4OnPlayer(CCSPlayerController p)
    {
        int count = 0;
        var weapons = P(p)?.WeaponServices?.MyWeapons;
        if (weapons == null) return 0;
        foreach (var handle in weapons)
        {
            var w = handle?.Value;
            if (w != null && w.IsValid && string.Equals(w.DesignerName, "weapon_c4", StringComparison.OrdinalIgnoreCase))
                count++;
        }
        return count;
    }

    private static void SetPropIfExists(object o, string name, object val)
    {
        try
        {
            var pi = o?.GetType().GetProperty(name);
            if (pi != null && pi.CanWrite) pi.SetValue(o, val);
        }
        catch { }
    }

    private static void ResetC4EntityState(CBasePlayerWeapon c4)
    {
        if (c4 == null || !c4.IsValid) return;
        SetPropIfExists(c4, "StartedArming", false);
        SetPropIfExists(c4, "ArmedTime", 0f);
        SetPropIfExists(c4, "BombPlacedAnimation", false);
        SetPropIfExists(c4, "IsPlantingViaUse", false);
        Dirty(c4, "CC4", "m_bStartedArming");
        Dirty(c4, "CC4", "m_fArmedTime");
        Dirty(c4, "CC4", "m_bBombPlacedAnimation");
        Dirty(c4, "CC4", "m_bIsPlantingViaUse");
    }

    private static void ResetPawnPlantDefuseState(CCSPlayerPawn pawn)
    {
        if (pawn == null || !pawn.IsValid) return;
        try
        {
            pawn.IsDefusing = false;
            pawn.ProgressBarDuration = 0;
            pawn.ProgressBarStartTime = 0f;
            if (pawn.VelocityModifier < 1f) pawn.VelocityModifier = 1f;
            Dirty(pawn, "CCSPlayerPawnBase", "m_bIsDefusing");
            Dirty(pawn, "CCSPlayerPawnBase", "m_iProgressBarDuration");
            Dirty(pawn, "CCSPlayerPawnBase", "m_flProgressBarStartTime");
            Dirty(pawn, "CCSPlayerPawn", "m_flVelocityModifier");
        }
        catch { }
    }

    // ---------- tick ----------

    public void OnTick()
    {
        var now = Server.CurrentTime;
        var delta = now - _lastTick;
        _lastTick = now;
        if (delta <= 0f || delta > 0.5f) delta = 0.05f;

        if (_moleWonRound)
        {
            DrawMoleWinPanel();
            HoldDefusedState();
            _bots?.TickPostRoundSleeperWin(delta, now);
            return;
        }

        if (!_roundLive) return;
        var bomb = Utilities.FindAllEntitiesByDesignerName<CBaseEntity>("planted_c4").FirstOrDefault();

        LogPlantDiag(now);
        _bots?.OnTick(delta, bomb);
        TickMole(delta, bomb);
        if (_cfg.DecoyEnabled) TickDecoy(delta, bomb);
    }

    // Logs the state of any human T holding attack or use with the C4 out. Slot numbers only, no names or roles.
    private static string ReadProp(object o, string name)
    {
        try
        {
            var pi = o.GetType().GetProperty(name);
            return pi == null ? "n/a" : (pi.GetValue(o)?.ToString() ?? "null");
        }
        catch { return "err"; }
    }

    private void LogPlantDiag(float now)
    {
        if (!DebugLogging) return;
        try
        {
            foreach (var p in Utilities.GetPlayers())
            {
                if (p == null || !p.IsValid || p.IsBot || p.TeamNum != 2 || !Alive(p)) continue;
                if ((p.Buttons & PlayerButtons.Attack) == 0 && (p.Buttons & PlayerButtons.Use) == 0) continue;

                var pawn = P(p);
                if (pawn == null || !pawn.IsValid) continue;

                var active = pawn.WeaponServices?.ActiveWeapon?.Value;
                if (active == null || !string.Equals(active.DesignerName, "weapon_c4", StringComparison.OrdinalIgnoreCase)) continue;

                if (_plantDiagAt.TryGetValue(p.Slot, out var last) && now - last < 0.5f) continue;
                _plantDiagAt[p.Slot] = now;

                var rules = Utilities.GetGameRules();
                int worldC4 = Utilities.FindAllEntitiesByDesignerName<CBaseEntity>("weapon_c4").Count();
                Log($"plant try: slot={p.Slot} inBombZone={ReadProp(pawn, "InBombZone")} " +
                    $"onGround={(pawn.Flags & (uint)PlayerFlags.FL_ONGROUND) != 0} ducking={(pawn.Flags & (uint)PlayerFlags.FL_DUCKING) != 0} " +
                    $"isDefusing={ReadProp(pawn, "IsDefusing")} blockingUse={ReadProp(pawn, "BlockingUseActionInProgress")} " +
                    $"velMod={pawn.VelocityModifier:0.00} c4Arming={ReadProp(active, "StartedArming")} " +
                    $"c4OnPlayer={CountC4OnPlayer(p)} worldC4={worldC4} c4Recreated={_c4Recreated.Contains(p.Slot)} " +
                    $"rulesPlanted={rules?.BombPlanted} rulesDefused={rules?.BombDefused} winStatus={rules?.RoundWinStatus} totalRounds={rules?.TotalRoundsPlayed}");
            }
        }
        catch { }
    }

    private bool IsHoldingUse(CCSPlayerController p)
    {
        if (p == null || !p.IsValid) return false;
        if (p.IsBot) return _bots != null && _bots.IsHoldingUse(p.Slot);
        return (p.Buttons & PlayerButtons.Use) != 0;
    }

    private void TickMole(float delta, CBaseEntity bomb)
    {
        if (_mole == null) { if (_defusing) StopDefuse(""); return; }
        var pawn = P(_mole);
        if (pawn == null || pawn.Health <= 0 || _mole.TeamNum != 2) { if (_defusing) StopDefuse(""); return; }
        if (bomb == null) { if (_defusing) StopDefuse(""); return; }

        var dist = (pawn.AbsOrigin! - bomb.AbsOrigin!).Length();
        if (dist > _cfg.Radius || !IsHoldingUse(_mole))
        {
            if (_defusing) StopDefuse("<br><br><br><br><br><br><br><br><font color='#ff9800'>DEFUSE INTERRUPTED</font>");
            return;
        }

        if (!_defusing)
        {
            _defusing = true;
            EmitWorld("c4.disarmstart");
            BeginDefuseBar(pawn, _cfg.DefuseTime);
            _bots?.OnDefuseStarted(_mole, isRealSleeper: true);
        }

        float needed = _cfg.DefuseTime;
        _progress += delta;

        HoldLikeDefuser(_mole, pawn);

        if (_progress >= needed) CompleteDefuse();
    }

    private void TickDecoy(float delta, CBaseEntity bomb)
    {
        if (_decoy == null) return;
        var pawn = P(_decoy);
        if (pawn == null || pawn.Health <= 0 || _decoy.TeamNum != 2) return;
        if (bomb == null) return;

        var dist = (pawn.AbsOrigin! - bomb.AbsOrigin!).Length();
        bool engaged = dist <= _cfg.Radius && IsHoldingUse(_decoy);

        if (!engaged)
        {
            if (_decoyBarActive) { ReleaseDefuser(_decoy, pawn); _decoyBarActive = false; }
            _decoyProgress = 0;
            _decoyLocked = false;
            return;
        }
        if (_decoyLocked) return;

        if (!_decoyBarActive)
        {
            BeginDefuseBar(pawn, _cfg.DecoyCap);
            EmitWorld("c4.disarmstart");
            _decoyBarActive = true;
            _bots?.OnDefuseStarted(_decoy, isRealSleeper: false);
        }
        HoldLikeDefuser(_decoy, pawn);
        _decoyProgress += delta;

        if (_decoyProgress < _cfg.DecoyCap) return;

        _decoyProgress = 0;
        _decoyLocked = true;
        ReleaseDefuser(_decoy, pawn);
        _decoyBarActive = false;
        if (!_decoy.IsBot)
            _decoy.PrintToCenterHtml("<br><br><br><br><br><br><br><br><font color='#ff5252'><b>FAILED</b></font><br><font class='fontSize-s'>You are the decoy.</font>");

        foreach (var t in Utilities.GetPlayers().Where(p => p != null && p.IsValid && p.TeamNum == 2 && !p.IsBot))
            t.PrintToChat($" {Orange}[DECOY]{Default} A defuse just failed. It was a decoy.");

        _bots?.OnDecoyDefuseFailed(_decoy, bomb.AbsOrigin);
    }

    private void CompleteDefuse()
    {
        _roundLive = false;
        _defusing = false;
        _progress = 0;
        ReleaseDefuser(_mole, P(_mole));

        EmitWorld("c4.disarmfinish");
        Pay(_mole, _cfg.MoleReward);
        _streak++;

        foreach (var ct in Utilities.GetPlayers().Where(p => p != null && p.IsValid && p.TeamNum == 3))
            Pay(ct, _cfg.CtHelperReward);

        _nextMole = _mole;
        _moleWonRound = true;
        _bots?.OnSleeperVictory(_mole);

        _sleeperDefused = true;
        _roundEnded = false;
        _ctScoreAtWin = CtScore();

        DefuseBombEntity();

        var rules = Utilities.GetGameRules();
        if (rules != null)
        {
            try { rules.BombPlanted = true; } catch { }
            try { rules.BombDefused = true; } catch { }
            Log($"CompleteDefuse: planted={rules.BombPlanted} defused={rules.BombDefused} winStatus={rules.RoundWinStatus} rounds={rules.TotalRoundsPlayed} ctScore={_ctScoreAtWin}");
        }

        _host.AddTimer(0.25f, FinishRoundEnd);
        _host.AddTimer(0.75f, FinishRoundEnd);
    }

    // Standard CT bot bomb defusal takeover (when Sleeper is dead or clock is critically low)
    internal void CompleteCtBotDefuse(CCSPlayerController bot)
    {
        if (!_roundLive || _sleeperDefused) return;
        _roundLive = false;
        _defusing = false;
        _progress = 0;
        _roundEnded = false;
        _ctScoreAtWin = CtScore();

        EmitWorld("c4.disarmfinish");
        DefuseBombEntity();

        if (Alive(_mole))
        {
            Pay(_mole, -_cfg.MoleFailPenalty);
            Server.PrintToChatAll($" {Green}[Game]{Default} {Yellow}{bot.PlayerName}{Default} beat the sleeper to it.");
        }

        var rules = Utilities.GetGameRules();
        if (rules != null)
        {
            try { rules.BombPlanted = true; } catch { }
            try { rules.BombDefused = true; } catch { }
        }

        _host.AddTimer(0.25f, () =>
        {
            if (_roundEnded) return;
            var r = Utilities.GetGameRules();
            if (r == null || r.RoundWinStatus != 0) return;
            if (CtScore() == _ctScoreAtWin)
            {
                _bonusGamePhase = r.GamePhase;
                _sleeperCtBonus++;
                AwardCtRoundWin(r);
            }
            try { r.BombDefused = true; r.BombPlanted = false; } catch { }
            r.TerminateRound(5f, RoundEndReason.BombDefused);
        });
    }

    private static void DefuseBombEntity()
    {
        var bomb = Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4").FirstOrDefault();
        if (bomb == null) return;

        try { bomb.BombDefused = true; } catch { }
        try { bomb.BombTicking = false; } catch { }
        try { bomb.BeingDefused = false; } catch { }
        try { bomb.DefuseCountDown = Server.CurrentTime; } catch { }
        Dirty(bomb, "CPlantedC4", "m_bBombDefused");
        Dirty(bomb, "CPlantedC4", "m_bBombTicking");
        Dirty(bomb, "CPlantedC4", "m_bBeingDefused");
        Dirty(bomb, "CPlantedC4", "m_flDefuseCountDown");
    }

    private void FinishRoundEnd()
    {
        if (!_sleeperDefused || !_moleWonRound || _roundEnded) return;

        var rules = Utilities.GetGameRules();
        if (rules == null) return;

        if (rules.RoundWinStatus != 0) return;

        int now = CtScore();
        if (now >= 0 && now == _ctScoreAtWin)
        {
            _bonusGamePhase = rules.GamePhase;
            _sleeperCtBonus++;
            AwardCtRoundWin(rules);
        }

        try
        {
            int roundIdx = rules.TotalRoundsPlayed;
            if (roundIdx >= 0 && roundIdx < rules.MatchStats_RoundResults.Length)
                rules.MatchStats_RoundResults[roundIdx] = 2;
        }
        catch { }

        try { rules.TotalRoundsPlayed++; } catch { }
        try { rules.RoundsPlayedThisPhase++; } catch { }
        try
        {
            rules.NumConsecutiveCTLoses = Math.Max(0, rules.NumConsecutiveCTLoses - 1);
            rules.NumConsecutiveTerroristLoses = Math.Min(4, rules.NumConsecutiveTerroristLoses + 1);
        }
        catch { }

        try { rules.BombDefused = true; } catch { }
        try { rules.BombPlanted = false; } catch { }

        rules.TerminateRound(5f, RoundEndReason.BombDefused);
        Log($"fallback round terminated for CTs (totalRounds={rules.TotalRoundsPlayed}, ctScore={CtScore()}, bonus={_sleeperCtBonus})");
    }

    private void HoldDefusedState()
    {
        if (!_sleeperDefused) return;

        var bomb = Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4").FirstOrDefault();
        if (bomb != null)
        {
            try { bomb.BombDefused = true; } catch { }
            try { bomb.BombTicking = false; } catch { }
            try { bomb.BeingDefused = false; } catch { }
        }
    }

    private static CCSTeam FindCtTeam()
    {
        try
        {
            return Utilities.FindAllEntitiesByDesignerName<CCSTeam>("cs_team_manager")
                .FirstOrDefault(t => t != null && t.IsValid && t.TeamNum == 3);
        }
        catch { return null; }
    }

    private static int CtScore()
    {
        try { return FindCtTeam()?.Score ?? -1; }
        catch { return -1; }
    }

    private static CCSTeam FindTTeam()
    {
        try
        {
            return Utilities.FindAllEntitiesByDesignerName<CCSTeam>("cs_team_manager")
                .FirstOrDefault(t => t != null && t.IsValid && t.TeamNum == 2);
        }
        catch { return null; }
    }

    private static int TScore()
    {
        try { return FindTTeam()?.Score ?? -1; }
        catch { return -1; }
    }

    private void RecordRealSleeperName(CCSPlayerController p)
    {
        if (p == null || !p.IsValid) return;
        if (!string.IsNullOrWhiteSpace(p.PlayerName) &&
            !string.Equals(p.PlayerName, "Unidentified Sleeper", StringComparison.OrdinalIgnoreCase))
        {
            _lastSleeperRealName = p.PlayerName;
        }
    }

    private string GetRealSleeperName()
    {
        if (_maskedMole != null && _maskedMole.IsValid && !string.IsNullOrWhiteSpace(_maskedMoleOriginalName))
            return _maskedMoleOriginalName;
        if (!string.IsNullOrWhiteSpace(_lastSleeperRealName))
            return _lastSleeperRealName;
        if (_gameMole != null && _gameMole.IsValid && !string.Equals(_gameMole.PlayerName, "Unidentified Sleeper", StringComparison.OrdinalIgnoreCase))
            return _gameMole.PlayerName;
        if (_mole != null && _mole.IsValid && !string.Equals(_mole.PlayerName, "Unidentified Sleeper", StringComparison.OrdinalIgnoreCase))
            return _mole.PlayerName;
        return null;
    }

    private bool IsMatchOver()
    {
        var rules = Utilities.GetGameRules();
        if (rules != null && rules.WarmupPeriod) return false;
        int ct = CtScore();
        int t = TScore();
        if (ct < 0 || t < 0) return false;
        int clinch = (MatchMaxRounds / 2) + 1;
        return ct >= clinch || t >= clinch || (ct + t) >= MatchMaxRounds;
    }

    internal bool IsPredictedFinalOnCtWin()
    {
        var rules = Utilities.GetGameRules();
        if (rules != null && rules.WarmupPeriod) return false;
        int ct = CtScore();
        int t = TScore();
        if (ct < 0 || t < 0) return false;
        int clinch = (MatchMaxRounds / 2) + 1;
        return (ct + 1) >= clinch || (ct + t + 1) >= MatchMaxRounds;
    }

    private void TryRevealSleeperAtMatchEnd(bool force = false)
    {
        if (_sleeperRevealedThisMatch) return;
        var rules = Utilities.GetGameRules();
        if (rules != null && rules.WarmupPeriod) return;
        if (!force && !IsMatchOver()) return;

        var realName = GetRealSleeperName();
        if (string.IsNullOrWhiteSpace(realName)) return;

        _sleeperRevealedThisMatch = true;
        Server.PrintToChatAll($" {Green}[Game]{Default} Match over! The sleeper was {Yellow}{realName}{Default}.");
    }

    private static void AwardCtRoundWin(CCSGameRules rules)
    {
        var ct = FindCtTeam();
        if (ct == null) { Log("AwardCtRoundWin: CT team manager not found"); return; }

        try
        {
            int before = ct.Score;
            int phase = rules?.GamePhase ?? 2;

            if (phase == 3)
            {
                ct.ScoreSecondHalf++;
                Dirty(ct, "CCSTeam", "m_scoreSecondHalf");
            }
            else if (phase == 4)
            {
                ct.ScoreOvertime++;
                Dirty(ct, "CCSTeam", "m_scoreOvertime");
            }
            else
            {
                ct.ScoreFirstHalf++;
                Dirty(ct, "CCSTeam", "m_scoreFirstHalf");
            }

            int phaseTotal = ct.ScoreFirstHalf + ct.ScoreSecondHalf + ct.ScoreOvertime;
            ct.Score = Math.Max(before + 1, phaseTotal);
            Dirty(ct, "CTeam", "m_iScore");
            Log($"CT score awarded: {before} -> {ct.Score}");
        }
        catch (Exception ex) { Log($"AwardCtRoundWin FAILED: {ex.GetType().Name}: {ex.Message}"); }
    }

    private static void EnsureCtBonusApplied(CCSGameRules rules, int bonus)
    {
        if (bonus <= 0) return;
        var ct = FindCtTeam();
        if (ct == null) return;

        try
        {
            int phase = rules?.GamePhase ?? 2;
            if (phase == 3)
            {
                ct.ScoreSecondHalf += bonus;
                Dirty(ct, "CCSTeam", "m_scoreSecondHalf");
            }
            else if (phase == 4)
            {
                ct.ScoreOvertime += bonus;
                Dirty(ct, "CCSTeam", "m_scoreOvertime");
            }
            else
            {
                ct.ScoreFirstHalf += bonus;
                Dirty(ct, "CCSTeam", "m_scoreFirstHalf");
            }

            ct.Score = ct.ScoreFirstHalf + ct.ScoreSecondHalf + ct.ScoreOvertime;
            Dirty(ct, "CTeam", "m_iScore");
        }
        catch { }
    }

    private const long DefaultMusicKit = 1;

    private static void SetPlayerName(CCSPlayerController p, string name)
    {
        if (p == null || !p.IsValid || string.IsNullOrEmpty(name)) return;
        try
        {
            p.PlayerName = name;
            Utilities.SetStateChanged(p, "CBasePlayerController", "m_iszPlayerName");
        }
        catch { }
    }

    private void RestoreMaskedMoleName()
    {
        if (_maskedMole != null && _maskedMole.IsValid && !string.IsNullOrEmpty(_maskedMoleOriginalName))
            SetPlayerName(_maskedMole, _maskedMoleOriginalName);

        if (_maskedMole != null && _maskedMole.IsValid && _maskedMoleOriginalSteamId != 0)
        {
            _maskedMole.SteamID = _maskedMoleOriginalSteamId;
            Utilities.SetStateChanged(_maskedMole, "CBasePlayerController", "m_steamID");
        }
        _maskedMoleOriginalSteamId = 0;

        _maskedMole = null;
        _maskedMoleOriginalName = null;
    }

    // ---------- native defuse look + defuser movement lock ----------

    internal void BeginBotDefuseBar(CCSPlayerPawn pawn, float seconds) => BeginDefuseBar(pawn, seconds);
    internal void HoldBotLikeDefuser(CCSPlayerController who, CCSPlayerPawn pawn) => HoldLikeDefuser(who, pawn);
    internal void ReleaseBotDefuser(CCSPlayerController who, CCSPlayerPawn pawn) => ReleaseDefuser(who, pawn);

    private static void BeginDefuseBar(CCSPlayerPawn pawn, float seconds)
    {
        if (pawn == null || !pawn.IsValid) return;
        try
        {
            pawn.ProgressBarDuration = Math.Max(1, (int)MathF.Round(seconds));
            pawn.ProgressBarStartTime = Server.CurrentTime;
            pawn.IsDefusing = true;
            Dirty(pawn, "CCSPlayerPawnBase", "m_iProgressBarDuration");
            Dirty(pawn, "CCSPlayerPawnBase", "m_flProgressBarStartTime");
            Dirty(pawn, "CCSPlayerPawnBase", "m_bIsDefusing");
        }
        catch { }
    }

    private void HoldLikeDefuser(CCSPlayerController who, CCSPlayerPawn pawn)
    {
        if (pawn == null || !pawn.IsValid || who == null) return;
        try
        {
            if (!pawn.IsDefusing)
            {
                pawn.IsDefusing = true;
                Dirty(pawn, "CCSPlayerPawnBase", "m_bIsDefusing");
            }

            if (pawn.VelocityModifier != 0f)
            {
                pawn.VelocityModifier = 0f;
                Dirty(pawn, "CCSPlayerPawn", "m_flVelocityModifier");
            }

            if ((pawn.Flags & (uint)PlayerFlags.FL_DUCKING) == 0)
            {
                pawn.Flags |= (uint)PlayerFlags.FL_DUCKING;
                Dirty(pawn, "CBaseEntity", "m_fFlags");
            }

            if (pawn.MovementServices is CCSPlayer_MovementServices move)
            {
                if (!move.Ducked || move.DuckAmount < 1f)
                {
                    move.Ducked = true;
                    move.DuckAmount = 1f;
                    Dirty(pawn, "CBasePlayerPawn", "m_pMovementServices");
                }
            }

            if (!who.IsBot)
            {
                var now = Server.CurrentTime;
                bool holding = (who.Buttons & PlayerButtons.Duck) != 0;
                if (!holding && (!_duckCmdAt.TryGetValue(who.Slot, out var last) || now - last > 0.1f))
                {
                    who.ExecuteClientCommand("+duck");
                    _duckCmdAt[who.Slot] = now;
                }
            }
        }
        catch { }
    }

    private void ReleaseDefuser(CCSPlayerController who, CCSPlayerPawn pawn)
    {
        try { if (who != null && who.IsValid && !who.IsBot) who.ExecuteClientCommand("-duck"); } catch { }
        if (who != null) _duckCmdAt.Remove(who.Slot);

        if (pawn == null || !pawn.IsValid) return;
        try
        {
            pawn.ProgressBarDuration = 0;
            pawn.ProgressBarStartTime = 0f;
            pawn.IsDefusing = false;
            pawn.VelocityModifier = 1f;
            pawn.Flags &= ~(uint)PlayerFlags.FL_DUCKING;

            if (pawn.MovementServices is CCSPlayer_MovementServices move)
            {
                move.Ducked = false;
                move.DuckAmount = 0f;
                Dirty(pawn, "CBasePlayerPawn", "m_pMovementServices");
            }

            Dirty(pawn, "CBaseEntity", "m_fFlags");
            Dirty(pawn, "CCSPlayerPawnBase", "m_iProgressBarDuration");
            Dirty(pawn, "CCSPlayerPawnBase", "m_flProgressBarStartTime");
            Dirty(pawn, "CCSPlayerPawnBase", "m_bIsDefusing");
            Dirty(pawn, "CCSPlayerPawn", "m_flVelocityModifier");
        }
        catch { }
    }

    internal static void MarkDirty(CBaseEntity ent, string cls, string field) => Dirty(ent, cls, field);

    private static void Dirty(CBaseEntity ent, string cls, string field)
    {
        if (ent == null || !ent.IsValid) return;
        try { Utilities.SetStateChanged(ent, cls, field); } catch { }
    }

    // ---------- sleeper victory panel ----------

    private const bool MaskMvpAvatar = true;
    private const string SleeperWinSubtitle = "The Sleeper defused the bomb.";
    private ulong _maskedMoleOriginalSteamId;

    private HookResult OnWinPanel(EventCsWinPanelRound e, GameEventInfo info)
    {
        if (!_moleWonRound) return HookResult.Continue;

        Log($"cs_win_panel_round hook fired; funfact was '{e.FunfactToken}'");
        e.FunfactToken = SleeperWinSubtitle;
        e.FunfactPlayer = null;
        e.FunfactData1 = 0;
        e.FunfactData2 = 0;
        e.FunfactData3 = 0;
        return HookResult.Continue;
    }

    private HookResult OnRoundMvp(EventRoundMvp e, GameEventInfo info)
    {
        if (!_moleWonRound) return HookResult.Continue;
        Log("round_mvp hook fired");
        if (_mole == null || !_mole.IsValid) return HookResult.Continue;

        e.Musickitid = DefaultMusicKit;
        e.Nomusic = 0;

        var original = e.Userid;
        if (original != null && original.IsValid && original.Slot != _mole.Slot)
        {
            try { if (original.MVPs > 0) original.MVPs--; } catch { }
            try { _mole.MVPs++; } catch { }
            Utilities.SetStateChanged(original, "CCSPlayerController", "m_iMVPs");
            Utilities.SetStateChanged(_mole, "CCSPlayerController", "m_iMVPs");
        }
        e.Userid = _mole;
        e.Reason = 3;

        if (_maskedMole == null)
        {
            _maskedMole = _mole;
            _maskedMoleOriginalName = _mole.PlayerName;
            SetPlayerName(_mole, "Unidentified Sleeper");

            if (MaskMvpAvatar)
            {
                _maskedMoleOriginalSteamId = _mole.SteamID;
                _mole.SteamID = 0;
                Utilities.SetStateChanged(_mole, "CBasePlayerController", "m_steamID");
            }
        }

        return HookResult.Continue;
    }

    private string _winPanelHtml;

    private void DrawMoleWinPanel()
    {
        if (_winPanelHtml == null)
        {
            var sb = new StringBuilder();
            sb.Append("<font color='#5ce075' class='fontSize-m'><b>&raquo;&nbsp;SLEEPER&nbsp;WINS&nbsp;&laquo;</b></font><br>");
            sb.Append("<font color='#ffffff' class='fontSize-s'>The&nbsp;Sleeper&nbsp;defused&nbsp;the&nbsp;bomb.</font>");
            _winPanelHtml = sb.ToString();
        }

        foreach (var p in Utilities.GetPlayers())
        {
            if (p != null && p.IsValid && !p.IsBot)
                p.PrintToCenterHtml(_winPanelHtml);
        }
    }

    // ---------- events ----------

    private HookResult OnBombDefused(EventBombDefused e, GameEventInfo info)
    {
        _roundLive = false;

        if (_sleeperDefused)
        {
            Log("bomb_defused fired from the engine");
            return HookResult.Continue;
        }

        if (Alive(_mole))
        {
            Pay(_mole, -_cfg.MoleFailPenalty);
            Server.PrintToChatAll($" {Green}[Game]{Default} A CT beat the sleeper to it.");
        }
        return HookResult.Continue;
    }

    private HookResult OnBombExploded(EventBombExploded e, GameEventInfo info)
    {
        if (_sleeperDefused) return HookResult.Continue;

        if (Alive(_mole))
        {
            Pay(_mole, -_cfg.MoleFailPenalty);
            Server.PrintToChatAll($" {Green}[Game]{Default} The bomb exploded. The sleeper failed.");
        }
        _roundLive = false;
        return HookResult.Continue;
    }

    private HookResult OnPlayerHurt(EventPlayerHurt e, GameEventInfo info)
    {
        var victim = e.Userid;
        var attacker = e.Attacker;
        if (victim == null || attacker == null || !victim.IsValid || !attacker.IsValid) return HookResult.Continue;

        // Post-defusal rule: CTs cannot harm the Sleeper; Ts can freely kill the Sleeper
        if (_moleWonRound && _mole != null && _mole.IsValid && victim.Slot == _mole.Slot)
        {
            if (attacker.TeamNum == 3)
            {
                SleeperBotAI.RefundDamageDirect(victim, e.DmgHealth, e.DmgArmor);
                return HookResult.Continue;
            }

            if (attacker.TeamNum == 2 && attacker.Slot != victim.Slot)
            {
                var mp = P(victim);
                if (mp != null && mp.Health > 1 && e.DmgHealth > 0)
                {
                    int extra = e.DmgHealth * 2;
                    mp.Health = Math.Max(1, mp.Health - extra);
                    Dirty(mp, "CBaseEntity", "m_iHealth");
                }
                return HookResult.Continue;
            }
        }

        if (_bots != null && _bots.OnPlayerHurtCheckProtection(attacker, victim, e.DmgHealth, e.DmgArmor))
            return HookResult.Continue;

        if (attacker.TeamNum != 2 || victim.TeamNum != 2 || attacker.Slot == victim.Slot) return HookResult.Continue;
        if (_markedSuspect == null || !_markedSuspect.IsValid || victim.Slot != _markedSuspect.Slot) return HookResult.Continue;

        var pawn = P(victim);
        if (pawn != null && pawn.Health > 1 && e.DmgHealth > 0)
        {
            int extra = e.DmgHealth * 2;
            pawn.Health = Math.Max(1, pawn.Health - extra);
            Dirty(pawn, "CBaseEntity", "m_iHealth");
        }

        return HookResult.Continue;
    }

    private HookResult OnPlayerDeath(EventPlayerDeath e, GameEventInfo info)
    {
        var victim = e.Userid;
        if (victim == null) return HookResult.Continue;

        var killer = e.Attacker;
        bool fromBotSyntheticKill = false;
        if ((killer == null || !killer.IsValid || killer.Slot == victim.Slot)
            && _bots != null && _bots.TryConsumePendingBotKill(victim.Slot, out var syntheticKiller))
        {
            killer = syntheticKiller;
            fromBotSyntheticKill = true;
        }

        bool wasMarkedSuspect = _markedSuspect != null && _markedSuspect.IsValid && victim.Slot == _markedSuspect.Slot;
        bool killedWasSleeper = _mole != null && victim.Slot == _mole.Slot;

        if (wasMarkedSuspect && killer != null && killer.IsValid && killer.TeamNum == 2 && killer.Slot != victim.Slot)
        {
            if (!fromBotSyntheticKill)
            {
                Pay(killer, 3300);
                if (!killer.IsBot)
                    killer.PrintToChat($" {Green}[Game]{Default} Suspect eliminated — teamkill penalty refunded.");
            }
            else
            {
                Server.PrintToChatAll($" {Green}[Game]{Default} {Yellow}{killer.PlayerName}{Default} eliminated marked suspect {Yellow}{victim.PlayerName}{Default}.");
            }
        }

        if (wasMarkedSuspect)
            _bots?.OnMarkedSuspectKilled(victim, killedWasSleeper);

        _bots?.OnPlayerDeath(victim, killer);

        if (victim.TeamNum == 2)
        {
            _suspectVotes.Remove(victim.Slot);
            foreach (var key in _suspectVotes.Where(kv => kv.Value == victim.Slot).Select(kv => kv.Key).ToList())
                _suspectVotes.Remove(key);
            if (wasMarkedSuspect) _markedSuspect = null;
            RecalculateSuspect(announce: false);
            RefreshSuspectGlow();
        }

        if (_decoy != null && victim.Slot == _decoy.Slot) _decoy = null;

        if (_mole == null || victim.Slot != _mole.Slot) return HookResult.Continue;

        _streak = 0;

        if (killer != null && killer.IsValid && killer.TeamNum == 2 && killer.Slot != _mole.Slot)
        {
            Pay(killer, _cfg.HunterReward);
            bool willInfect = _mode == SleeperMode.Infected && _cfg.InfectionEnabled && _infections < _cfg.MaxInfections;

            if (!killer.IsBot)
            {
                killer.PrintToChat(willInfect
                    ? $" {Green}[Game]{Default} You found the sleeper. +${_cfg.HunterReward}"
                    : $" {Green}[Game]{Default} Target eliminated. +${_cfg.HunterReward}");
            }

            if (willInfect)
            {
                _mole = null;
                _host.AddTimer(0.4f, () =>
                {
                    if (!_roundLive || !Alive(killer) || killer.TeamNum != 2) return;
                    _mole = killer;
                    _gameMole = killer;
                    RecordRealSleeperName(killer);
                    _infections++;
                    _bots?.OnMoleInfected(killer);
                    if (!killer.IsBot)
                        killer.PrintToChat($" {Red}[INFECTION]{Default} The role is yours now. You are the sleeper.");
                    Server.PrintToChatAll($" {Green}[Game]{Default} The sleeper has passed to another T.");
                });
                return HookResult.Continue;
            }
        }

        _bots?.OnSleeperDown();
        return HookResult.Continue;
    }

    private HookResult OnRoundEnd(EventRoundEnd e, GameEventInfo info)
    {
        _roundLive = false;
        _defusing = false;
        _roundEnded = true;
        int gen = ++_roundGen;
        if (_mole != null) ReleaseDefuser(_mole, P(_mole));
        if (_decoy != null) ReleaseDefuser(_decoy, P(_decoy));
        _bots?.OnRoundEnd();
        RemoveSuspectGlow();

        if (_sleeperCtBonus > 0 && !_sleeperDefused)
        {
            _host.AddTimer(0.05f, () =>
            {
                var rules = Utilities.GetGameRules();
                if (rules != null && !rules.WarmupPeriod && rules.GamePhase == _bonusGamePhase)
                    EnsureCtBonusApplied(rules, _sleeperCtBonus);
            });
        }

        _host.AddTimer(0.25f, () =>
        {
            if (gen != _roundGen) return;
            TryRevealSleeperAtMatchEnd(force: false);
        });

        if (_cfg.Persist && Alive(_mole)) _nextMole = _mole;
        else _nextMole = null;

        return HookResult.Continue;
    }

    private HookResult OnDisconnect(EventPlayerDisconnect e, GameEventInfo info)
    {
        if (e.Userid == null) return HookResult.Continue;
        int slot = e.Userid.Slot;
        _bots?.OnDisconnect(slot);

        if (_mole != null && slot == _mole.Slot) _mole = null;
        if (_gameMole != null && slot == _gameMole.Slot) _gameMole = null;
        if (_nextMole != null && slot == _nextMole.Slot) _nextMole = null;
        if (_decoy != null && slot == _decoy.Slot) _decoy = null;
        if (_maskedMole != null && slot == _maskedMole.Slot) { _maskedMole = null; _maskedMoleOriginalName = null; }

        _suspectVotes.Remove(slot);
        _modeVotes.Remove(slot);
        _mapVotes.Remove(slot);
        foreach (var key in _suspectVotes.Where(kv => kv.Value == slot).Select(kv => kv.Key).ToList())
            _suspectVotes.Remove(key);
        if (_markedSuspect != null && slot == _markedSuspect.Slot) _markedSuspect = null;
        RecalculateSuspect(announce: false);
        RefreshSuspectGlow();

        return HookResult.Continue;
    }

    // ---------- intel ----------

    private void SendIntel()
    {
        if (!_roundLive || _mole == null || _mole.IsBot || P(_mole)?.AbsOrigin == null) return;
        var origin = P(_mole).AbsOrigin!;

        var sb = new StringBuilder("<b>INTEL</b><br><font class='fontSize-s'>");
        foreach (var ct in Utilities.GetPlayers().Where(p => p != null && p.IsValid && p.TeamNum == 3 && Alive(p)))
        {
            var d = P(ct)!.AbsOrigin! - origin;
            sb.Append($"{ct.PlayerName}: {d.Length():0}u {Compass(MathF.Atan2(d.Y, d.X) * 180f / MathF.PI)}<br>");
        }
        sb.Append("</font>");
        _mole.PrintToCenterHtml(sb.ToString());
    }

    private static string Compass(float deg)
    {
        string[] dirs = { "E", "NE", "N", "NW", "W", "SW", "S", "SE" };
        int i = (int)MathF.Round((((deg % 360f) + 360f) % 360f) / 45f) % 8;
        return dirs[i];
    }

    // ---------- commands (human + bot shared logic) ----------

    private void CmdHelp(CCSPlayerController p, CommandInfo info)
    {
        string[] lines =
        {
            "!help - Displays all Chat Commands and their functions.",
            "!whoami - Privately tells you your current role (Sleeper, Decoy, Terrorist, or Counter Terrorist).",
            "!jam [T-Side Only] - Blocks CT !meet and !drone commands for 10 seconds on a shared 30-second Terrorist cooldown.",
            "!sus <name> [T-Side Only] - Lets alive Terrorists vote on a player to lift all friendly-fire penalties against them once a majority agrees.",
            "!meet <location> [CT-Side Only] - Tells the Sleeper where to meet. Typos are auto-corrected to the nearest callout; 2 minute shared CT cooldown.",
            "!drone [CT-Side Only] - Reveals the Sleeper's and Decoy's current map callouts without revealing who is who (30s shared CT cooldown).",
            "!vote <standard|infection> - Vote on the next match's ruleset while the end-of-match vote is open.",
            "!mapvote <number> - Vote for the next map once the victory screen has passed.",
            "!forcemode <standard|infection> [Admin] - Forces the ruleset (overrides an open vote)."
        };

        if (p != null && p.IsValid)
        {
            foreach (var line in lines)
                p.PrintToChat($" {Green}[Game]{Default} {line}");
        }
        else
        {
            foreach (var line in lines)
                info.ReplyToCommand(line);
        }
    }

    private void CmdWhoAmI(CCSPlayerController p, CommandInfo info)
    {
        if (p == null) return;
        if (_mole != null && p.Slot == _mole.Slot) { info.ReplyToCommand("You are the Sleeper."); return; }
        if (_decoy != null && p.Slot == _decoy.Slot) { info.ReplyToCommand("You are the Decoy."); return; }
        if (p.TeamNum == 2) { info.ReplyToCommand("You are a Terrorist."); return; }
        if (p.TeamNum == 3) { info.ReplyToCommand("You are a Counter Terrorist."); return; }
        info.ReplyToCommand("You are a Spectator.");
    }

    private static string CleanMeetLocation(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().Trim('"', '\'').Replace("\r", " ").Replace("\n", " ");
        while (s.Contains("  ")) s = s.Replace("  ", " ");
        if (s.Length > 40) s = s.Substring(0, 40).Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    // Intercepts say/say_team so a typed !meet never echoes to chat.
    private HookResult OnClientCommand(int playerSlot, string command, string argString)
    {
        if (!string.Equals(command, "say", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(command, "say_team", StringComparison.OrdinalIgnoreCase))
            return HookResult.Continue;

        var raw = (argString ?? "").Trim();
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
            raw = raw.Substring(1, raw.Length - 2).Trim();

        bool bang = raw.StartsWith("!meet", StringComparison.OrdinalIgnoreCase);
        bool dot = raw.StartsWith(".meet", StringComparison.OrdinalIgnoreCase);
        if (!bang && !dot) return HookResult.Continue;

        // Guard against "!meeting"
        if (raw.Length > 5 && !char.IsWhiteSpace(raw[5])) return HookResult.Continue;

        var player = Utilities.GetPlayerFromSlot(playerSlot);
        if (player == null || !player.IsValid) return HookResult.Continue;

        string rest = raw.Length > 5 ? raw.Substring(5).Trim() : "";
        HandleMeetChat(player, rest);
        return HookResult.Stop;
    }

    private void HandleMeetChat(CCSPlayerController p, string rawLocation)
    {
        if (p == null || !p.IsValid) return;

        if (p.TeamNum != 3)
        {
            p.PrintToChat($" {Green}[Game]{Default} !meet is Counter-Terrorist only.");
            return;
        }

        if (!_roundLive || !_rolesAssigned)
        {
            p.PrintToChat($" {Green}[Game]{Default} Comms are not ready yet.");
            return;
        }

        var now = Server.CurrentTime;
        if (now < _meetCooldownUntil)
        {
            int rem = (int)MathF.Ceiling(_meetCooldownUntil - now);
            p.PrintToChat($" {Green}[Game]{Default} Meet comms on cooldown ({rem}s remaining).");
            return;
        }

        var location = CleanMeetLocation(rawLocation);
        if (location == null)
        {
            p.PrintToChat($" {Green}[Game]{Default} Usage: !meet <location> (e.g. long doors, mid, b site)");
            return;
        }

        ExecuteMeetInternal(p, location, out bool jammed);
        if (jammed)
            p.PrintToChat($" {Red}[Game]{Default} Signal jammed.");
    }

    internal bool BotExecuteMeet(CCSPlayerController bot, string location, out bool jammed, out bool onCooldown)
    {
        jammed = false;
        onCooldown = false;
        if (bot == null || !bot.IsValid || bot.TeamNum != 3 || !_roundLive || !_rolesAssigned) return false;

        var clean = CleanMeetLocation(location);
        if (clean == null) return false;

        if (Server.CurrentTime < _meetCooldownUntil)
        {
            onCooldown = true;
            return true;
        }

        ExecuteMeetInternal(bot, clean, out jammed);
        return true;
    }

    private void ExecuteMeetInternal(CCSPlayerController sender, string rawLocation, out bool jammed)
    {
        jammed = false;
        if (sender == null || !sender.IsValid) return;

        var now = Server.CurrentTime;

        // Correct whatever was typed into the nearest real callout, and take its position.
        string canonical = null;
        Vector pos = null;
        _bots?.TryAutocorrectMeetLocation(rawLocation, sender, out canonical, out pos);
        if (string.IsNullOrWhiteSpace(canonical))
            canonical = CleanMeetLocation(rawLocation);
        if (string.IsNullOrWhiteSpace(canonical)) return;

        _meetCooldownUntil = now + MeetCooldownSeconds;

        if (now < _jamUntil)
        {
            jammed = true;
            _bots?.OnMeetCommandUsed(sender, true, canonical, null, false, pos);
            return;
        }

        foreach (var ct in Utilities.GetPlayers().Where(x => x != null && x.IsValid && x.TeamNum == 3 && !x.IsBot))
        {
            if (ct.Slot == sender.Slot)
                ct.PrintToChat($" {Green}[Game]{Default} Sent: meet at {Yellow}{canonical}{Default}.");
            else
                ct.PrintToChat($" {Green}[Game]{Default} {Yellow}{sender.PlayerName}{Default} sent meet location: {Yellow}{canonical}{Default}.");
        }

        bool moleAlive = _mole != null && _mole.IsValid && Alive(_mole) && _mole.TeamNum == 2;
        bool decoyAlive = _decoy != null && _decoy.IsValid && Alive(_decoy) && _decoy.TeamNum == 2;

        CCSPlayerController recipient = null;
        bool toDecoy = false;

        // 20% chance the Decoy accidentally receives the message instead of the Sleeper
        if (decoyAlive && Random.Shared.NextDouble() < MeetDecoyLeakChance)
        {
            recipient = _decoy;
            toDecoy = true;
        }
        else if (moleAlive)
        {
            recipient = _mole;
        }

        if (recipient != null && !recipient.IsBot)
            recipient.PrintToChat($" {LightBlue}[COMMS]{Default} The CTs want to meet at {Yellow}{canonical}{Default}.");

        _bots?.OnMeetCommandUsed(sender, false, canonical, recipient, toDecoy, pos);
    }

    private void BuildDroneReport(out List<string> places, out int deceasedCount, out bool allDead)
    {
        places = new List<string>();
        deceasedCount = 0;

        bool moleAlive = _mole != null && _mole.IsValid && Alive(_mole) && _mole.TeamNum == 2;
        if (moleAlive)
            places.Add(FormatPlaceName(P(_mole)?.LastPlaceName));
        else
            deceasedCount++;

        if (_decoySpawnedThisRound)
        {
            bool decoyAlive = _decoy != null && _decoy.IsValid && Alive(_decoy) && _decoy.TeamNum == 2;
            if (decoyAlive)
                places.Add(FormatPlaceName(P(_decoy)?.LastPlaceName));
            else
                deceasedCount++;
        }

        if (places.Count == 2 && Random.Shared.Next(2) == 1)
            (places[0], places[1]) = (places[1], places[0]);

        allDead = places.Count == 0;
    }

    private void CmdDrone(CCSPlayerController p, CommandInfo info)
    {
        if (p == null || !p.IsValid || p.TeamNum != 3) return;

        if (!_rolesAssigned)
        {
            p.PrintToChat($" {Green}[Game]{Default} Drone is not ready yet.");
            return;
        }

        var now = Server.CurrentTime;
        if (now < _droneCooldownUntil)
        {
            int rem = (int)MathF.Ceiling(_droneCooldownUntil - now);
            p.PrintToChat($" {Green}[Game]{Default} Drone is on cooldown ({rem}s remaining).");
            return;
        }

        _droneCooldownUntil = now + 30f;

        if (now < _jamUntil)
        {
            p.PrintToChat($" {Red}[Game]{Default} Signal jammed.");
            _bots?.OnDroneUsed(p, jammed: true, places: null, deceasedCount: 0, allDead: false);
            return;
        }

        BuildDroneReport(out var places, out int deceasedCount, out bool allDead);

        if (allDead)
        {
            p.PrintToChat(_decoySpawnedThisRound
                ? $" {Green}[Game]{Default} No signals detected — both targets are deceased."
                : $" {Green}[Game]{Default} No signal detected — target is deceased.");
        }
        else if (places.Count == 2)
        {
            if (string.Equals(places[0], places[1], StringComparison.OrdinalIgnoreCase))
                p.PrintToChat($" {Green}[Game]{Default} Two signals detected near {Yellow}{places[0]}{Default}.");
            else
                p.PrintToChat($" {Green}[Game]{Default} Signals detected near {Yellow}{places[0]}{Default} and {Yellow}{places[1]}{Default}.");
        }
        else if (deceasedCount > 0)
        {
            p.PrintToChat($" {Green}[Game]{Default} One signal detected near {Yellow}{places[0]}{Default} (other target deceased).");
        }
        else
        {
            p.PrintToChat($" {Green}[Game]{Default} Signal detected near {Yellow}{places[0]}{Default}.");
        }

        _bots?.OnDroneUsed(p, jammed: false, places: places, deceasedCount: deceasedCount, allDead: allDead);
    }

    internal bool BotExecuteDrone(CCSPlayerController bot, out bool jammed, out bool onCooldown, out List<string> places, out int deceasedCount, out bool allDead)
    {
        jammed = false;
        onCooldown = false;
        places = new List<string>();
        deceasedCount = 0;
        allDead = false;
        if (bot == null || !bot.IsValid || bot.TeamNum != 3 || !_rolesAssigned) return false;

        var now = Server.CurrentTime;
        if (now < _droneCooldownUntil)
        {
            onCooldown = true;
            return true;
        }

        _droneCooldownUntil = now + 30f;

        if (now < _jamUntil)
        {
            jammed = true;
            _bots?.OnDroneUsed(bot, jammed: true, places: null, deceasedCount: 0, allDead: false);
            return true;
        }

        BuildDroneReport(out places, out deceasedCount, out allDead);
        _bots?.OnDroneUsed(bot, jammed: false, places: places, deceasedCount: deceasedCount, allDead: allDead);
        return true;
    }

    private void CmdJam(CCSPlayerController p, CommandInfo info)
    {
        if (p == null || !p.IsValid || p.TeamNum != 2) return;

        if (!_roundLive || !_rolesAssigned)
        {
            p.PrintToChat($" {Green}[Game]{Default} Jammer is not ready yet.");
            return;
        }

        if (!Alive(p))
        {
            p.PrintToChat($" {Green}[Game]{Default} You must be alive to use the jammer.");
            return;
        }

        var now = Server.CurrentTime;
        if (now < _jamCooldownUntil)
        {
            int rem = (int)MathF.Ceiling(_jamCooldownUntil - now);
            p.PrintToChat($" {Green}[Game]{Default} Jammer is on cooldown ({rem}s remaining).");
            return;
        }

        ActivateJam(p);
    }

    internal bool BotExecuteJam(CCSPlayerController bot)
    {
        if (bot == null || !bot.IsValid || bot.TeamNum != 2 || !_roundLive || !_rolesAssigned || !Alive(bot)) return false;
        if (Server.CurrentTime < _jamCooldownUntil) return false;
        ActivateJam(bot);
        return true;
    }

    private void ActivateJam(CCSPlayerController who)
    {
        var now = Server.CurrentTime;
        _jamCooldownUntil = now + 30f;
        _jamUntil = now + 10f;

        foreach (var t in Utilities.GetPlayers().Where(x => x != null && x.IsValid && x.TeamNum == 2 && !x.IsBot))
            t.PrintToChat($" {Green}[Game]{Default} {Yellow}{who.PlayerName}{Default} activated the jammer! CT meet and drone blocked for 10s.");
    }

    private void CmdSuspect(CCSPlayerController p, CommandInfo info)
    {
        if (p == null || !p.IsValid || p.TeamNum != 2) return;

        if (!_roundLive)
        {
            p.PrintToChat($" {Green}[Game]{Default} Suspect voting is only active during a live round.");
            return;
        }

        if (!Alive(p))
        {
            p.PrintToChat($" {Green}[Game]{Default} Only alive Terrorists can vote.");
            return;
        }

        var query = info.ArgCount > 1 ? info.ArgString.Trim() : null;
        if (string.IsNullOrWhiteSpace(query))
        {
            if (_markedSuspect != null && _markedSuspect.IsValid)
                p.PrintToChat($" {Green}[Game]{Default} Current suspect: {Yellow}{_markedSuspect.PlayerName}{Default}. Usage: !sus <name>");
            else
                p.PrintToChat($" {Green}[Game]{Default} Usage: !sus <player name>");
            return;
        }

        var aliveTs = Utilities.GetPlayers()
            .Where(x => x != null && x.IsValid && x.TeamNum == 2 && Alive(x))
            .ToList();

        var matches = aliveTs
            .Where(x => x.PlayerName.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            p.PrintToChat($" {Green}[Game]{Default} No alive Terrorist matches \"{query}\".");
            return;
        }

        if (matches.Count > 1)
        {
            p.PrintToChat($" {Green}[Game]{Default} Multiple Terrorists match \"{query}\". Be more specific.");
            return;
        }

        var target = matches[0];
        if (target.Slot == p.Slot)
        {
            p.PrintToChat($" {Green}[Game]{Default} You cannot vote for yourself.");
            return;
        }

        ApplySuspectVote(p, target, aliveTs);
        _bots?.OnHumanSuspectVote(p, target);
    }

    internal bool BotExecuteSuspectVote(CCSPlayerController bot, CCSPlayerController target)
    {
        if (bot == null || !bot.IsValid || !_roundLive || !Alive(bot) || bot.TeamNum != 2) return false;
        if (target == null || !target.IsValid || !Alive(target) || target.TeamNum != 2 || target.Slot == bot.Slot) return false;

        var aliveTs = Utilities.GetPlayers()
            .Where(x => x != null && x.IsValid && x.TeamNum == 2 && Alive(x))
            .ToList();

        ApplySuspectVote(bot, target, aliveTs);
        return true;
    }

    private void ApplySuspectVote(CCSPlayerController voter, CCSPlayerController target, List<CCSPlayerController> aliveTs)
    {
        _suspectVotes[voter.Slot] = target.Slot;

        int needed = aliveTs.Count / 2 + 1;
        int votes = _suspectVotes.Values.Count(s => s == target.Slot);

        foreach (var t in aliveTs.Where(x => !x.IsBot))
            t.PrintToChat($" {Green}[Game]{Default} {Yellow}{voter.PlayerName}{Default} suspects {Yellow}{target.PlayerName}{Default} ({votes}/{needed}).");

        RecalculateSuspect(announce: true);
    }

    private void RecalculateSuspect(bool announce)
    {
        var aliveTs = Utilities.GetPlayers()
            .Where(x => x != null && x.IsValid && x.TeamNum == 2 && Alive(x))
            .ToList();

        if (aliveTs.Count < 2)
        {
            _markedSuspect = null;
            RefreshSuspectGlow();
            return;
        }

        int needed = aliveTs.Count / 2 + 1;
        var aliveSlots = aliveTs.Select(x => x.Slot).ToHashSet();

        var top = _suspectVotes
            .Where(kv => aliveSlots.Contains(kv.Key) && aliveSlots.Contains(kv.Value))
            .GroupBy(kv => kv.Value)
            .Select(g => new { Slot = g.Key, Count = g.Count() })
            .OrderByDescending(x => x.Count)
            .FirstOrDefault();

        CCSPlayerController nextSuspect = (top != null && top.Count >= needed)
            ? aliveTs.FirstOrDefault(x => x.Slot == top.Slot)
            : null;

        if (nextSuspect?.Slot == _markedSuspect?.Slot) return;

        _markedSuspect = nextSuspect;
        RefreshSuspectGlow();

        if (announce && _markedSuspect != null)
        {
            foreach (var t in aliveTs.Where(x => !x.IsBot))
                t.PrintToChat($" {Red}[SUSPECT]{Default} {Yellow}{_markedSuspect.PlayerName}{Default} has majority suspicion — friendly-fire penalties against them are lifted!");
        }
    }

    internal static string CleanPlaceName(string raw) => FormatPlaceName(raw);

    private static string FormatPlaceName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "an unknown area";
        var cleaned = raw.Replace('_', ' ').Trim();
        var sb = new StringBuilder(cleaned.Length + 6);
        for (int i = 0; i < cleaned.Length; i++)
        {
            char c = cleaned[i];
            if (i > 0 && char.IsUpper(c) && cleaned[i - 1] != ' ' &&
                (!char.IsUpper(cleaned[i - 1]) || (i + 1 < cleaned.Length && char.IsLower(cleaned[i + 1]))))
            {
                sb.Append(' ');
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    // ---------- helpers ----------

    internal static CCSPlayerPawn GetPawn(CCSPlayerController p) => P(p);
    internal static bool IsAlive(CCSPlayerController p) => Alive(p);
    internal static void PlayWorldSound(string sound) => EmitWorld(sound);
    internal void LogDebug(string msg) => Log(msg);

    private static CCSPlayerPawn P(CCSPlayerController p)
    {
        if (p == null) return null;
        try
        {
            var pawn = p.Pawn?.Value as CCSPlayerPawn;
            if (pawn != null) return pawn;
        }
        catch { }
        try { return p.PlayerPawn?.Value; }
        catch { return null; }
    }

    private static bool Alive(CCSPlayerController p)
    {
        if (p == null) return false;
        try { if (p.PawnIsAlive) return true; } catch { }
        return (P(p)?.Health ?? 0) > 0;
    }

    private static string SegBar(int pct, string fill)
    {
        int filled = (int)Math.Round(pct / 5.0);
        var sb = new StringBuilder();
        for (int i = 0; i < 20; i++)
        {
            var c = i < filled ? fill : "#00000066";
            sb.Append($"<span style='background-color:{c};width:9px;height:5px;margin-right:1px;'>&nbsp;</span>");
        }
        return sb.ToString();
    }

    private static string DefuseHud(float progress, float needed, string label, string color)
    {
        int pct = (int)Math.Clamp(progress / needed * 100, 0, 100);
        return "<br><br><br><br><br><br><br><br>" +
               $"<font class='fontSize-s'>{label}</font><br>" +
               SegBar(pct, color) + "<br>" +
               $"<font class='fontSize-s' color='#b0b0b0'>{progress:0.0}s</font>";
    }

    private static readonly bool DebugLogging = true;

    private static void Log(string msg)
    {
        if (!DebugLogging) return;
        try { Server.PrintToConsole($"[Sleeper] {msg}"); } catch { }
    }

    private void StopDefuse(string hud)
    {
        _defusing = false;
        _progress = 0;
        ReleaseDefuser(_mole, P(_mole));
        EmitWorld("c4.cleardefuse");
        if (!string.IsNullOrEmpty(hud) && _mole != null && !_mole.IsBot) _mole.PrintToCenterHtml(hud);
    }

    private static void EmitWorld(string sound)
    {
        try
        {
            var bomb = Utilities.FindAllEntitiesByDesignerName<CBaseEntity>("planted_c4").FirstOrDefault();
            bomb?.EmitSound(sound);
        }
        catch { }
    }

    private void Pay(CCSPlayerController p, int amount)
    {
        if (p.InGameMoneyServices == null) return;
        p.InGameMoneyServices.Account = Math.Max(0, p.InGameMoneyServices.Account + amount);
        Utilities.SetStateChanged(p, "CCSPlayerController", "m_pInGameMoneyServices");
    }
}
