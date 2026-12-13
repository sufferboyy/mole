using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Utils;
using System.Drawing;
using System.Globalization;
using System.Text;
using static CounterStrikeSharp.API.Modules.Utils.ChatColors;

namespace Sleeper;

public sealed class SleeperEngine
{
    private readonly BasePlugin _host;
    private SleeperConfig _cfg;

    private SleeperMode _mode = SleeperMode.Standard;
    private SleeperMode? _pendingMode;

    private CCSPlayerController _mole;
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
    private readonly Dictionary<ulong, MoleStats> _stats = new();

    private bool _moleWonRound;
    private readonly Dictionary<int, CPointWorldText> _winBanners = new();
    private readonly Dictionary<int, float> _duckCmdAt = new();

    public SleeperMode Mode => _mode;
    public SleeperMode? PendingMode => _pendingMode;

    public SleeperEngine(BasePlugin host) => _host = host;

    public void Load()
    {
        _cfg = SleeperConfig.Load(_host.ModuleDirectory);
        _mode = _cfg.Mode.Equals("infected", StringComparison.OrdinalIgnoreCase)
            ? SleeperMode.Infected
            : SleeperMode.Standard;

        _host.RegisterEventHandler<EventRoundStart>(OnRoundStart);
        _host.RegisterEventHandler<EventRoundFreezeEnd>(OnFreezeEnd);
        _host.RegisterEventHandler<EventBombDefused>(OnBombDefused);
        _host.RegisterEventHandler<EventBombExploded>(OnBombExploded);
        _host.RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath);
        _host.RegisterEventHandler<EventPlayerSpawn>(OnPlayerSpawn);
        _host.RegisterEventHandler<EventRoundEnd>(OnRoundEnd, HookMode.Pre);
        _host.RegisterEventHandler<EventPlayerDisconnect>(OnDisconnect);
        _host.RegisterEventHandler<EventCsWinPanelRound>(OnWinPanel, HookMode.Pre);
        _host.RegisterEventHandler<EventRoundMvp>(OnRoundMvp, HookMode.Pre);
        _host.RegisterListener<Listeners.CheckTransmit>(OnCheckTransmit);

        _host.AddCommand("whoami", "Are you the mole?", CmdWhoAmI);
        _host.AddCommand("board", "Mole leaderboard.", (p, i) => PrintBoardTo(p));
        _host.AddCommand("mode", "Show or set the ruleset. !mode infected", CmdMode);
    }

    // ---------- mode ----------

    public void QueueMode(SleeperMode mode)
    {
        _pendingMode = mode;
        Server.PrintToChatAll($" {Green}[SLEEPER]{Default} Ruleset queued: {Yellow}{mode.ToString().ToLower()}{Default}. Applies next round.");
    }

    private void CmdMode(CCSPlayerController p, CommandInfo info)
    {
        var arg = info.ArgCount > 1 ? info.GetArg(1).ToLowerInvariant() : null;

        if (arg == null)
        {
            var suffix = _pendingMode.HasValue
                ? $" (queued: {_pendingMode.Value.ToString().ToLowerInvariant()})"
                : "";
            info.ReplyToCommand($"Current ruleset: {_mode.ToString().ToLowerInvariant()}{suffix}");
            info.ReplyToCommand("Use !mode standard or !mode infected");
            return;
        }

        if (arg is not ("standard" or "infected"))
        {
            info.ReplyToCommand("Unknown ruleset. Use standard or infected.");
            return;
        }

        var target = arg == "infected" ? SleeperMode.Infected : SleeperMode.Standard;
        if (target == _mode && _pendingMode == null)
        {
            info.ReplyToCommand("Already on that ruleset.");
            return;
        }

        _pendingMode = target;
        Server.PrintToChatAll($" {Green}[SLEEPER]{Default} Ruleset queued: {Yellow}{arg}{Default}. Applies next round.");
    }

    // ---------- round flow ----------

    private HookResult OnRoundStart(EventRoundStart e, GameEventInfo info)
    {
        ClearWinBanners();

        if (_pendingMode.HasValue && _pendingMode.Value != _mode)
        {
            _mode = _pendingMode.Value;
            _cfg.ApplyModePreset(_mode);
            SleeperConfig.Save(_host.ModuleDirectory, _cfg);
            _pendingMode = null;
            Server.PrintToChatAll($" {Green}[SLEEPER]{Default} Ruleset is now {Yellow}{_mode.ToString().ToLowerInvariant()}{Default}.");
        }

        _mole = null; _decoy = null; _progress = 0; _decoyProgress = 0;
        _defusing = false; _decoyLocked = false; _decoyBarActive = false;
        _moleWonRound = false;
        _infections = 0; _assignTries = 0; _roundLive = true;

        _host.AddTimer(_cfg.RevealDelay, AssignRoles);
        if (_mode == SleeperMode.Infected && _cfg.IntelEnabled)
            _host.AddTimer(_cfg.RevealDelay + _cfg.IntelDelay, SendIntel);

        return HookResult.Continue;
    }

    private HookResult OnFreezeEnd(EventRoundFreezeEnd e, GameEventInfo info)
    {
        _host.AddTimer(_cfg.RevealDelay, AssignRoles);
        return HookResult.Continue;
    }

    private void AssignRoles()
    {
        if (!_roundLive || _mole != null) return;

        var ts = Utilities.GetPlayers()
            .Where(p => p.TeamNum == 2 && (_cfg.AllowBots || !p.IsBot))
            .ToList();

        if (ts.Count == 0)
        {
            if (++_assignTries <= 8) _host.AddTimer(1.0f, AssignRoles);
            return;
        }
        _assignTries = 0;

        var carried = _nextMole != null && _streak > 0 && _streak < _cfg.MaxStreak
            ? ts.FirstOrDefault(p => p.Slot == _nextMole.Slot)
            : null;

        if (carried != null)
        {
            _mole = carried;
        }
        else
        {
            _streak = 0;
            if (Random.Shared.NextDouble() < _cfg.NoMoleChance) return;
            var pool = ts.Count > 1 ? ts.Where(p => p.SteamID != _lastMoleId).ToList() : ts;
            if (pool.Count == 0) pool = ts;
            _mole = pool[Random.Shared.Next(pool.Count)];
        }

        _lastMoleId = _mole.SteamID;
        Gear(_mole);

        _mole.PrintToChat($" {Green}[SLEEPER]{Default} You are the {Red}MOLE{Default}. Hold {Yellow}E{Default} on the bomb.");
        if (_streak > 0)
        {
            _mole.PrintToChat($" {Green}[SLEEPER]{Default} You survived. Streak: {_streak}.");
            if (_streak >= 3) Server.PrintToChatAll(
                $" {Green}[SLEEPER]{Default} {Yellow}{_mole.PlayerName}{Default} is on a {_streak}-round mole streak.");
        }

        if (!_cfg.DecoyEnabled || Random.Shared.NextDouble() > _cfg.DecoyChance) return;
        var decoyPool = ts.Where(p => p.Slot != _mole.Slot).ToList();
        if (decoyPool.Count == 0) return;

        _decoy = decoyPool[Random.Shared.Next(decoyPool.Count)];
        _decoy.PrintToChat($" {Orange}[DECOY]{Default} You are the {Orange}DECOY{Default}. " +
                           $"Hold {Yellow}E{Default} on the bomb for {_cfg.DecoyCap:0}s — it looks identical but never finishes.");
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
            UpdateWinBanners();
            return;
        }

        if (!_roundLive) return;
        var bomb = Utilities.FindAllEntitiesByDesignerName<CBaseEntity>("planted_c4").FirstOrDefault();

        TickMole(delta, bomb);
        if (_cfg.DecoyEnabled) TickDecoy(delta, bomb);
    }

    private void TickMole(float delta, CBaseEntity bomb)
    {
        if (_mole == null) { if (_defusing) StopDefuse(""); return; }
        var pawn = P(_mole);
        if (pawn == null || pawn.Health <= 0 || _mole.TeamNum != 2) { if (_defusing) StopDefuse(""); return; }
        if (bomb == null) { if (_defusing) StopDefuse(""); return; }

        var dist = (pawn.AbsOrigin! - bomb.AbsOrigin!).Length();
        if (dist > _cfg.Radius || (_mole.Buttons & PlayerButtons.Use) == 0)
        {
            if (_defusing) StopDefuse("<br><br><br><br><br><br><br><br><font color='#ff9800'>DEFUSE INTERRUPTED</font>");
            return;
        }

        if (!_defusing)
        {
            _defusing = true;
            EmitWorld("c4.disarmstart");
            BeginDefuseBar(pawn, _cfg.DefuseTime);   // native CT defuse bar
        }

        float needed = _cfg.DefuseTime;
        _progress += delta;

        HoldLikeDefuser(_mole, pawn);                 // crouch + frozen in place

        if (_progress >= needed) CompleteDefuse();
    }

    private void TickDecoy(float delta, CBaseEntity bomb)
    {
        if (_decoy == null) return;
        var pawn = P(_decoy);
        if (pawn == null || pawn.Health <= 0 || _decoy.TeamNum != 2) return;
        if (bomb == null) return;

        var dist = (pawn.AbsOrigin! - bomb.AbsOrigin!).Length();
        bool engaged = dist <= _cfg.Radius && (_decoy.Buttons & PlayerButtons.Use) != 0;

        if (!engaged)
        {
            if (_decoyBarActive) { ReleaseDefuser(_decoy, pawn); _decoyBarActive = false; }
            _decoyProgress = 0;
            _decoyLocked = false;
            return;
        }
        if (_decoyLocked) return;

        // identical to the real thing: same native bar, same crouch/freeze
        if (!_decoyBarActive) { BeginDefuseBar(pawn, _cfg.DecoyCap); EmitWorld("c4.disarmstart"); _decoyBarActive = true; }
        HoldLikeDefuser(_decoy, pawn);
        _decoyProgress += delta;

        if (_decoyProgress < _cfg.DecoyCap) return;

        _decoyProgress = 0;
        _decoyLocked = true;
        ReleaseDefuser(_decoy, pawn);
        _decoyBarActive = false;
        _decoy.PrintToCenterHtml("<br><br><br><br><br><br><br><br><font color='#ff5252'><b>FAILED</b></font><br><font class='fontSize-s'>You are the decoy.</font>");

        foreach (var t in Utilities.GetPlayers().Where(p => p.TeamNum == 2))
            t.PrintToChat($" {Orange}[DECOY]{Default} A defuse just failed. It was a decoy.");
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
        Stat(_mole).Defuses++;

        foreach (var ct in Utilities.GetPlayers().Where(p => p.TeamNum == 3))
            Pay(ct, _cfg.CtHelperReward);

        _nextMole = _mole;
        _moleWonRound = true;

        SpawnWinBanners();
        Utilities.GetGameRules()?.TerminateRound(5f, RoundEndReason.BombDefused);
    }

    // ---------- top-center MOLE WINS world-text banner ----------

    private void SpawnWinBanners()
    {
        ClearWinBanners();

        foreach (var p in Utilities.GetPlayers())
        {
            if (p == null || !p.IsValid || p.IsBot) continue;

            var wt = Utilities.CreateEntityByName<CPointWorldText>("point_worldtext");
            if (wt == null) continue;

            wt.MessageText = "»   MOLE WINS   «\nThe mole defused the bomb.";
            wt.Enabled = true;
            wt.Fullbright = true;
            wt.Color = Color.FromArgb(255, 92, 224, 117);
            wt.FontSize = 110f;
            wt.WorldUnitsPerPx = 0.032f;
            wt.JustifyHorizontal = PointWorldTextJustifyHorizontal_t.POINT_WORLD_TEXT_JUSTIFY_HORIZONTAL_CENTER;
            wt.JustifyVertical = PointWorldTextJustifyVertical_t.POINT_WORLD_TEXT_JUSTIFY_VERTICAL_CENTER;
            wt.ReorientMode = PointWorldTextReorientMode_t.POINT_WORLD_TEXT_REORIENT_NONE;
            wt.DrawBackground = true;
            wt.BackgroundBorderWidth = 0.45f;
            wt.BackgroundBorderHeight = 0.25f;
            wt.DispatchSpawn();

            _winBanners[p.Slot] = wt;
        }

        UpdateWinBanners();
    }

    private void UpdateWinBanners()
    {
        if (_winBanners.Count == 0) return;

        foreach (var p in Utilities.GetPlayers())
        {
            if (p == null || !p.IsValid || !_winBanners.TryGetValue(p.Slot, out var wt) || !wt.IsValid)
                continue;

            if (!TryGetViewerCamera(p, out var eyePos, out var eyeAng))
                continue;

            float pitchRad = eyeAng.X * (MathF.PI / 180f);
            float yawRad = eyeAng.Y * (MathF.PI / 180f);

            float cp = MathF.Cos(pitchRad), sp = MathF.Sin(pitchRad);
            float cy = MathF.Cos(yawRad), sy = MathF.Sin(yawRad);

            var forward = new Vector(cp * cy, cp * sy, -sp);
            var up = new Vector(sp * cy, sp * sy, cp);

            const float dist = 50f;
            const float upOffset = 16.5f;

            var pos = new Vector(
                eyePos.X + forward.X * dist + up.X * upOffset,
                eyePos.Y + forward.Y * dist + up.Y * upOffset,
                eyePos.Z + forward.Z * dist + up.Z * upOffset
            );

            var ang = new QAngle(0f, eyeAng.Y + 270f, eyeAng.X);
            wt.Teleport(pos, ang, new Vector(0f, 0f, 0f));
        }
    }

    private static bool TryGetViewerCamera(CCSPlayerController p, out Vector eyePos, out QAngle eyeAng)
    {
        eyePos = default!;
        eyeAng = default!;

        var pawn = P(p);
        if (pawn != null && pawn.IsValid && pawn.Health > 0 && pawn.AbsOrigin != null)
        {
            var vo = pawn.ViewOffset;
            eyePos = new Vector(pawn.AbsOrigin.X + vo.X, pawn.AbsOrigin.Y + vo.Y, pawn.AbsOrigin.Z + vo.Z);
            eyeAng = pawn.EyeAngles;
            return true;
        }

        var obs = p.ObserverPawn?.Value;
        if (obs != null && obs.IsValid)
        {
            var target = obs.ObserverServices?.ObserverTarget?.Value as CCSPlayerPawn;
            if (target != null && target.IsValid && target.AbsOrigin != null)
            {
                var vo = target.ViewOffset;
                eyePos = new Vector(target.AbsOrigin.X + vo.X, target.AbsOrigin.Y + vo.Y, target.AbsOrigin.Z + vo.Z);
                eyeAng = target.EyeAngles;
                return true;
            }

            if (obs.AbsOrigin != null)
            {
                var vo = obs.ViewOffset;
                eyePos = new Vector(obs.AbsOrigin.X + vo.X, obs.AbsOrigin.Y + vo.Y, obs.AbsOrigin.Z + vo.Z);
                eyeAng = obs.V_angle;
                return true;
            }
        }

        return false;
    }

    private void ClearWinBanners()
    {
        foreach (var wt in _winBanners.Values)
        {
            try { if (wt != null && wt.IsValid) wt.Remove(); } catch { }
        }
        _winBanners.Clear();
    }

    private void OnCheckTransmit(CCheckTransmitInfoList infoList)
    {
        if (_winBanners.Count == 0) return;

        foreach ((CCheckTransmitInfo info, CCSPlayerController? player) in infoList)
        {
            int viewerSlot = player != null && player.IsValid ? player.Slot : -1;
            foreach (var kvp in _winBanners)
            {
                if (kvp.Key == viewerSlot) continue;
                var wt = kvp.Value;
                if (wt != null && wt.IsValid)
                    info.TransmitEntities.Remove(wt);
            }
        }
    }

    // ---------- native defuse look + defuser movement lock ----------

    private static void BeginDefuseBar(CCSPlayerPawn pawn, float seconds)
    {
        if (pawn == null) return;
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
        if (pawn == null || who == null) return;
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

            var now = Server.CurrentTime;
            bool holding = (who.Buttons & PlayerButtons.Duck) != 0;
            if (!holding && (!_duckCmdAt.TryGetValue(who.Slot, out var last) || now - last > 0.1f))
            {
                who.ExecuteClientCommand("+duck");
                _duckCmdAt[who.Slot] = now;
            }
        }
        catch { }
    }

    private void ReleaseDefuser(CCSPlayerController who, CCSPlayerPawn pawn)
    {
        try { if (who != null && who.IsValid) who.ExecuteClientCommand("-duck"); } catch { }
        if (who != null) _duckCmdAt.Remove(who.Slot);

        if (pawn == null) return;
        try
        {
            pawn.ProgressBarDuration = 0;
            pawn.ProgressBarStartTime = 0f;
            pawn.IsDefusing = false;
            pawn.VelocityModifier = 1f;
            Dirty(pawn, "CCSPlayerPawnBase", "m_iProgressBarDuration");
            Dirty(pawn, "CCSPlayerPawnBase", "m_flProgressBarStartTime");
            Dirty(pawn, "CCSPlayerPawnBase", "m_bIsDefusing");
            Dirty(pawn, "CCSPlayerPawn", "m_flVelocityModifier");
        }
        catch { }
    }

    private static void Dirty(CBaseEntity ent, string cls, string field)
    {
        try { Utilities.SetStateChanged(ent, cls, field); } catch { }
    }

    // ---------- stock round-end / MVP suppression on mole victory ----------

    private HookResult OnWinPanel(EventCsWinPanelRound e, GameEventInfo info)
    {
        if (!_moleWonRound) return HookResult.Continue;
        info.DontBroadcast = true;
        return HookResult.Handled;
    }

    private HookResult OnRoundMvp(EventRoundMvp e, GameEventInfo info)
    {
        if (!_moleWonRound) return HookResult.Continue;
        info.DontBroadcast = true;
        return HookResult.Handled;
    }

    // ---------- events ----------

    private HookResult OnBombDefused(EventBombDefused e, GameEventInfo info)
    {
        if (Alive(_mole))
        {
            Pay(_mole, -_cfg.MoleFailPenalty);
            Server.PrintToChatAll($" {Green}[SLEEPER]{Default} A CT beat the mole, {Yellow}{_mole.PlayerName}{Default}, to it.");
        }
        _roundLive = false;
        return HookResult.Continue;
    }

    private HookResult OnBombExploded(EventBombExploded e, GameEventInfo info)
    {
        if (Alive(_mole))
        {
            Pay(_mole, -_cfg.MoleFailPenalty);
            Server.PrintToChatAll($" {Green}[SLEEPER]{Default} The mole was {Yellow}{_mole.PlayerName}{Default}. They failed.");
        }
        _roundLive = false;
        return HookResult.Continue;
    }

    private HookResult OnPlayerDeath(EventPlayerDeath e, GameEventInfo info)
    {
        var victim = e.Userid;
        if (victim == null) return HookResult.Continue;

        if (_decoy != null && victim.Slot == _decoy.Slot) _decoy = null;

        if (_cfg.RevealToSpectators && _mole != null)
            victim.PrintToChat($" {Green}[SLEEPER]{Default} Spectating: the mole is {Yellow}{_mole.PlayerName}{Default}.");

        if (_mole == null || victim.Slot != _mole.Slot) return HookResult.Continue;

        var killer = e.Attacker;
        Stat(_mole).Deaths++;
        _streak = 0;

        if (killer != null && killer.TeamNum == 2 && killer.Slot != _mole.Slot)
        {
            Pay(killer, _cfg.HunterReward);
            Stat(killer).Kills++;
            killer.PrintToChat($" {Green}[SLEEPER]{Default} You found the mole. +${_cfg.HunterReward}");

            if (_mode == SleeperMode.Infected && _cfg.InfectionEnabled && _infections < _cfg.MaxInfections)
            {
                _mole = null;
                _host.AddTimer(0.4f, () =>
                {
                    if (!_roundLive || !Alive(killer) || killer.TeamNum != 2) return;
                    _mole = killer;
                    _infections++;
                    Gear(killer);
                    killer.PrintToChat($" {Red}[INFECTED]{Default} The role is yours now. You are the mole.");
                    Server.PrintToChatAll($" {Green}[SLEEPER]{Default} The mole has passed to another T.");
                });
                return HookResult.Continue;
            }
        }

        Server.PrintToChatAll($" {Green}[SLEEPER]{Default} The mole, {Yellow}{_mole.PlayerName}{Default}, is down. " +
                              $"{LightBlue}CTs must defuse themselves.");
        return HookResult.Continue;
    }

    private HookResult OnPlayerSpawn(EventPlayerSpawn e, GameEventInfo info)
    {
        var p = e.Userid;
        if (p == null) return HookResult.Continue;
        _host.AddTimer(0.2f, () =>
        {
            if (_mole != null && p.Slot == _mole.Slot) Gear(p);
        });
        return HookResult.Continue;
    }

    private HookResult OnRoundEnd(EventRoundEnd e, GameEventInfo info)
    {
        _roundLive = false;
        _defusing = false;

        if (_cfg.Persist && Alive(_mole)) _nextMole = _mole;
        else _nextMole = null;

        if (_cfg.Leaderboard) PrintBoard();
        StartRevealCam();

        if (_moleWonRound)
        {
            info.DontBroadcast = true;
            return HookResult.Handled;
        }

        return HookResult.Continue;
    }

    private HookResult OnDisconnect(EventPlayerDisconnect e, GameEventInfo info)
    {
        if (e.Userid == null) return HookResult.Continue;
        if (_winBanners.Remove(e.Userid.Slot, out var wt))
        {
            try { if (wt != null && wt.IsValid) wt.Remove(); } catch { }
        }
        if (_mole != null && e.Userid.Slot == _mole.Slot) _mole = null;
        if (_nextMole != null && e.Userid.Slot == _nextMole.Slot) _nextMole = null;
        if (_decoy != null && e.Userid.Slot == _decoy.Slot) _decoy = null;
        return HookResult.Continue;
    }

    // ---------- reveal cam / intel ----------

    private void StartRevealCam()
    {
        if (!_cfg.RevealCam || _mole == null) return;

        Server.PrintToChatAll($" {Green}[SLEEPER]{Default} Mole cam: {Yellow}{_mole.PlayerName}{Default}.");

        foreach (var p in Utilities.GetPlayers())
        {
            if (p.Slot == _mole.Slot) continue;
            if (p.TeamNum != 1 && Alive(p)) continue;
            Spectate(p, _mole);
        }
    }

    private static void Spectate(CCSPlayerController viewer, CCSPlayerController target)
    {
        try
        {
            var name = target.PlayerName.Replace("\"", "");
            viewer.ExecuteClientCommand($"spec_player \"{name}\"");
        }
        catch { }
    }

    private void SendIntel()
    {
        if (!_roundLive || P(_mole)?.AbsOrigin == null) return;
        var origin = P(_mole).AbsOrigin!;

        var sb = new StringBuilder("<b>INTEL</b><br><font class='fontSize-s'>");
        foreach (var ct in Utilities.GetPlayers().Where(p => p.TeamNum == 3 && Alive(p)))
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

    // ---------- commands ----------

    private void CmdWhoAmI(CCSPlayerController p, CommandInfo info)
    {
        if (_mole != null && p.Slot == _mole.Slot) { info.ReplyToCommand("You are the MOLE."); return; }
        if (_decoy != null && p.Slot == _decoy.Slot) { info.ReplyToCommand("You are the DECOY."); return; }
        if (p.TeamNum != 2 && _mole != null) { info.ReplyToCommand($"The mole is {_mole.PlayerName}."); return; }
        info.ReplyToCommand("You are not the mole.");
    }

    // ---------- helpers ----------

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

    private void Gear(CCSPlayerController p)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_cfg.MoleGloves)) p.GiveNamedItem(_cfg.MoleGloves);
            if (!string.IsNullOrWhiteSpace(_cfg.MoleKnife)) p.GiveNamedItem(_cfg.MoleKnife);
        }
        catch { }
    }

    private void StopDefuse(string hud)
    {
        _defusing = false;
        _progress = 0;
        ReleaseDefuser(_mole, P(_mole));
        EmitWorld("c4.cleardefuse");
        if (!string.IsNullOrEmpty(hud) && _mole != null) _mole.PrintToCenterHtml(hud);
    }

    // Plays from the planted bomb so it sounds like a real defuse to everyone nearby.
    private static void EmitWorld(string sound)
    {
        try
        {
            var bomb = Utilities.FindAllEntitiesByDesignerName<CBaseEntity>("planted_c4").FirstOrDefault();
            bomb?.EmitSound(sound);
        }
        catch { }
    }

    private static void Emit(CCSPlayerController p, string sound)
    {
        try { p.EmitSound(sound); } catch { }
    }

    private MoleStats Stat(CCSPlayerController p)
    {
        if (!_stats.TryGetValue(p.SteamID, out var s)) _stats[p.SteamID] = s = new MoleStats();
        s.Name = p.PlayerName;
        return s;
    }

    private void Pay(CCSPlayerController p, int amount)
    {
        if (p.InGameMoneyServices == null) return;
        p.InGameMoneyServices.Account = Math.Max(0, p.InGameMoneyServices.Account + amount);
        Utilities.SetStateChanged(p, "CCSPlayerController", "m_pInGameMoneyServices");
    }

    private void PrintBoard()
    {
        var top = _stats.Values.OrderByDescending(s => s.Score).Take(3).ToList();
        if (top.Count == 0) return;
        Server.PrintToChatAll($" {Green}[SLEEPER]{Default} Most Wanted:");
        for (int i = 0; i < top.Count; i++)
            Server.PrintToChatAll($"   {i + 1}. {top[i].Name} — {top[i].Defuses} defused / {top[i].Kills} found / {top[i].Deaths} lost");
    }

    private void PrintBoardTo(CCSPlayerController p)
    {
        var top = _stats.Values.OrderByDescending(s => s.Score).Take(5).ToList();
        if (top.Count == 0) { p.PrintToChat("No mole stats yet."); return; }
        for (int i = 0; i < top.Count; i++)
            p.PrintToChat($"   {i + 1}. {top[i].Name} — {top[i].Score} pts");
    }
}
