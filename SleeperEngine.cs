using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Utils;
using System.Net;
using System.Runtime.InteropServices;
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

    private bool _moleWonRound;
    private CCSPlayerController _maskedMole;
    private string _maskedMoleOriginalName;
    private readonly Dictionary<int, float> _duckCmdAt = new();

    private readonly List<string> _intelSuspects = new();
    private bool _rolesAssigned;
    private float _droneCooldownUntil;

    private float _jamCooldownUntil;
    private float _jamUntil;
    private readonly Dictionary<int, int> _suspectVotes = new();
    private CCSPlayerController _markedSuspect;

    public SleeperMode Mode => _mode;
    public SleeperMode? PendingMode => _pendingMode;

    public SleeperEngine(BasePlugin host) => _host = host;

    public void Load()
    {
        _cfg = SleeperConfig.Load(_host.ModuleDirectory);
        _mode = _cfg.Mode.Equals("infected", StringComparison.OrdinalIgnoreCase)
            ? SleeperMode.Infected
            : SleeperMode.Standard;

        _host.RegisterListener<Listeners.CheckTransmit>(OnCheckTransmit);
        _host.RegisterEventHandler<EventRoundStart>(OnRoundStart);
        _host.RegisterEventHandler<EventRoundFreezeEnd>(OnFreezeEnd);
        _host.RegisterEventHandler<EventBombDefused>(OnBombDefused);
        _host.RegisterEventHandler<EventBombExploded>(OnBombExploded);
        _host.RegisterEventHandler<EventPlayerHurt>(OnPlayerHurt);
        _host.RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath);
        _host.RegisterEventHandler<EventPlayerSpawn>(OnPlayerSpawn);
        _host.RegisterEventHandler<EventRoundEnd>(OnRoundEnd);
        _host.RegisterEventHandler<EventPlayerDisconnect>(OnDisconnect);
        _host.RegisterEventHandler<EventCsWinPanelRound>(OnWinPanel, HookMode.Pre);
        _host.RegisterEventHandler<EventRoundMvp>(OnRoundMvp, HookMode.Pre);

        _host.AddCommand("help", "Displays all Chat Commands and their functions.", CmdHelp);
        _host.AddCommand("whoami", "Check your role.", CmdWhoAmI);
        _host.AddCommand("intel", "CT intel on sleeper suspects.", CmdIntel);
        _host.AddCommand("drone", "CT drone scan for sleeper location (30s team cooldown).", CmdDrone);
        _host.AddCommand("jam", "T signal jammer to block CT intel and drone (30s team cooldown).", CmdJam);
        _host.AddCommand("suspect", "Vote a Terrorist as suspect to lift FF penalties. !suspect <name>", CmdSuspect);
        _host.AddCommand("mode", "Show or set the ruleset (Admin). !mode infected", CmdMode);
    }

    // ---------- mode ----------

    public void QueueMode(SleeperMode mode)
    {
        _pendingMode = mode;
        Server.PrintToChatAll($" {Green}[Game]{Default} Ruleset queued: {Yellow}{mode.ToString().ToLower()}{Default}. Applies next round.");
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
            return;
        }

        if (p != null && !AdminManager.PlayerHasPermissions(p, "@css/generic"))
        {
            info.ReplyToCommand("You do not have permission to change the ruleset.");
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
        Server.PrintToChatAll($" {Green}[Game]{Default} Ruleset queued: {Yellow}{arg}{Default}. Applies next round.");
    }

    // ---------- round flow ----------

    private HookResult OnRoundStart(EventRoundStart e, GameEventInfo info)
    {
        RestoreMaskedMoleName();

        if (_pendingMode.HasValue && _pendingMode.Value != _mode)
        {
            _mode = _pendingMode.Value;
            _cfg.ApplyModePreset(_mode);
            SleeperConfig.Save(_host.ModuleDirectory, _cfg);
            _pendingMode = null;
            Server.PrintToChatAll($" {Green}[Game]{Default} Ruleset is now {Yellow}{_mode.ToString().ToLowerInvariant()}{Default}.");
        }

        _mole = null; _decoy = null; _progress = 0; _decoyProgress = 0;
        _defusing = false; _decoyLocked = false; _decoyBarActive = false;
        _moleWonRound = false;
        _winPanelHtml = null;
        ClearWinTitle();
        _intelSuspects.Clear();
        _rolesAssigned = false;
        _droneCooldownUntil = 0f;
        _jamCooldownUntil = 0f;
        _jamUntil = 0f;
        _suspectVotes.Clear();
        _markedSuspect = null;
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
            if (Random.Shared.NextDouble() < _cfg.NoMoleChance)
            {
                _rolesAssigned = true;
                return;
            }
            var pool = ts.Count > 1 ? ts.Where(p => p.SteamID != _lastMoleId).ToList() : ts;
            if (pool.Count == 0) pool = ts;
            _mole = pool[Random.Shared.Next(pool.Count)];
        }

        _lastMoleId = _mole.SteamID;
        Gear(_mole);

        _mole.PrintToChat($" {Green}[Game]{Default} You are the {Red}SLEEPER{Default}. Hold {Yellow}E{Default} on the bomb.");
        if (_streak > 0)
        {
            _mole.PrintToChat($" {Green}[Game]{Default} You survived. Streak: {_streak}.");
            if (_streak >= 3) Server.PrintToChatAll(
                $" {Green}[Game]{Default} {Yellow}{_mole.PlayerName}{Default} is on a {_streak}-round sleeper streak.");
        }

        var decoyPool = ts.Where(p => p.Slot != _mole.Slot).ToList();
        if (_cfg.DecoyEnabled && decoyPool.Count > 0 && Random.Shared.NextDouble() <= _cfg.DecoyChance)
        {
            _decoy = decoyPool[Random.Shared.Next(decoyPool.Count)];
            _decoy.PrintToChat($" {Orange}[DECOY]{Default} You are the {Orange}DECOY{Default}. " +
                               $"Hold {Yellow}E{Default} on the bomb for {_cfg.DecoyCap:0}s — it looks identical but never finishes.");
        }

        BuildIntelSuspects(decoyPool);
        _rolesAssigned = true;
    }

    private void BuildIntelSuspects(List<CCSPlayerController> otherTs)
    {
        _intelSuspects.Clear();
        if (_mole == null) return;

        _intelSuspects.Add(_mole.PlayerName);

        if (_decoy != null)
        {
            _intelSuspects.Add(_decoy.PlayerName);
        }
        else if (otherTs.Count > 0)
        {
            var fallback = otherTs[Random.Shared.Next(otherTs.Count)];
            _intelSuspects.Add(fallback.PlayerName);
        }

        if (_intelSuspects.Count == 2 && Random.Shared.Next(2) == 1)
            (_intelSuspects[0], _intelSuspects[1]) = (_intelSuspects[1], _intelSuspects[0]);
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

        foreach (var ct in Utilities.GetPlayers().Where(p => p.TeamNum == 3))
            Pay(ct, _cfg.CtHelperReward);

        _nextMole = _mole;
        _moleWonRound = true;
        ShowWinTitle();

        Utilities.GetGameRules()?.TerminateRound(5f, RoundEndReason.BombDefused);
    }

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

            // Force crouched state directly on pawn flags and movement services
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

    private static void Dirty(CBaseEntity ent, string cls, string field)
    {
        try { Utilities.SetStateChanged(ent, cls, field); } catch { }
    }

    // ---------- sleeper victory panel (replaces stock ROUND LOST panel) ----------

    // Avatar masking: the MVP card loads the avatar from the player's SteamID, so the ID is zeroed
    // while the card shows and restored at the next round start. Set to false to disable.
    private const bool MaskMvpAvatar = true;
    private const string SleeperWinSubtitle = "The Sleeper defused the bomb.";
    private ulong _maskedMoleOriginalSteamId;

    // The stock banner text is built client-side and can't be edited; this hook only logs.
    private HookResult OnWinPanel(EventCsWinPanelRound e, GameEventInfo info)
    {
        if (!_moleWonRound) return HookResult.Continue;

        Log($"cs_win_panel_round hook fired; funfact was '{e.FunfactToken}'");
        return HookResult.Continue;
    }

    private HookResult OnRoundMvp(EventRoundMvp e, GameEventInfo info)
    {
        if (!_moleWonRound) return HookResult.Continue;
        Log($"round_mvp hook fired; stock MVP = {e.Userid?.PlayerName}; mole = {_mole?.PlayerName}");
        if (_mole == null || !_mole.IsValid) return HookResult.Continue;

        // The sleeper is always the MVP when they win.
        var original = e.Userid;
        if (original != null && original.IsValid && original.Slot != _mole.Slot)
        {
            try { if (original.MVPs > 0) original.MVPs--; } catch { }
            try { _mole.MVPs++; } catch { }
            Utilities.SetStateChanged(original, "CCSPlayerController", "m_iMVPs");
            Utilities.SetStateChanged(_mole, "CCSPlayerController", "m_iMVPs");
        }
        e.Userid = _mole;
        e.Reason = 3;   // "defused the bomb"

        // Mask identity: name now, avatar via SteamID.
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

    // Center-HTML box is a fixed ~300px region that clips content and ignores bigger fonts, so it
    // can't hold a large title. Flip to true to also show it.
    private const bool UseCenterHtmlFallback = false;
    private string _winPanelHtml;

    private void DrawMoleWinPanel()
    {
        if (!UseCenterHtmlFallback) return;
        if (_winPanelHtml == null)
        {
            const string pad = "&nbsp;&nbsp;";
            _winPanelHtml =
                $"<font color='#5ce075' class='fontSize-l'><b>{pad}SLEEPER&nbsp;WINS{pad}</b></font><br>" +
                $"<font color='#e6f5ea' class='fontSize-s'>The&nbsp;Sleeper&nbsp;defused&nbsp;the&nbsp;bomb.</font>";
        }
        foreach (var p in Utilities.GetPlayers())
            if (p != null && p.IsValid && !p.IsBot) p.PrintToCenterHtml(_winPanelHtml);
    }

    // ---- big on-screen title (world text placed in front of each player's view) ----
    // One pair of point_worldtext entities per human player, placed along their view direction and
    // set to always face them, visible only to that player via CheckTransmit.
    private readonly Dictionary<uint, int> _winTextOwner = new();   // entity index -> owner slot
    private readonly List<CPointWorldText> _winTexts = new();

    private void ShowWinTitle()
    {
        ClearWinTitle();
        foreach (var viewer in Utilities.GetPlayers())
        {
            try
            {
                if (viewer == null || !viewer.IsValid || viewer.IsBot) continue;
                var vp = P(viewer);
                if (vp == null || vp.AbsOrigin == null) continue;

                var ang = vp.EyeAngles;
                double pitch = ang.X * Math.PI / 180.0, yaw = ang.Y * Math.PI / 180.0;
                float fx = (float)(Math.Cos(pitch) * Math.Cos(yaw));
                float fy = (float)(Math.Cos(pitch) * Math.Sin(yaw));
                float fz = (float)(-Math.Sin(pitch));

                const float dist = 90f;
                float eyeZ = vp.AbsOrigin.Z + 64f;
                float cx = vp.AbsOrigin.X + fx * dist;
                float cy = vp.AbsOrigin.Y + fy * dist;
                float cz = eyeZ + fz * dist;

                SpawnWinText(viewer, "SLEEPER WINS", 72f, 0.22f, cx, cy, cz + 9f,
                    System.Drawing.Color.FromArgb(255, 92, 224, 117));
                SpawnWinText(viewer, SleeperWinSubtitle, 30f, 0.22f, cx, cy, cz - 5f,
                    System.Drawing.Color.FromArgb(255, 235, 245, 238));
                SpawnWinText(viewer, "MVP: Unidentified Sleeper", 24f, 0.22f, cx, cy, cz - 13f,
                    System.Drawing.Color.FromArgb(255, 155, 232, 173));
            }
            catch (Exception ex) { Log($"win title FAILED for a viewer: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    private void SpawnWinText(CCSPlayerController viewer, string text, float fontSize, float unitsPerPx,
        float x, float y, float z, System.Drawing.Color color)
    {
        var wt = Utilities.CreateEntityByName<CPointWorldText>("point_worldtext");
        if (wt == null || !wt.IsValid) { Log("win title FAILED: could not create point_worldtext"); return; }

        wt.MessageText = text;
        wt.Enabled = true;
        wt.Fullbright = true;
        wt.FontSize = fontSize;
        wt.WorldUnitsPerPx = unitsPerPx;
        wt.Color = color;
        wt.JustifyHorizontal = PointWorldTextJustifyHorizontal_t.POINT_WORLD_TEXT_JUSTIFY_HORIZONTAL_CENTER;
        wt.JustifyVertical = PointWorldTextJustifyVertical_t.POINT_WORLD_TEXT_JUSTIFY_VERTICAL_CENTER;
        wt.ReorientMode = PointWorldTextReorientMode_t.POINT_WORLD_TEXT_REORIENT_AROUND_UP;
        wt.DispatchSpawn();
        wt.Teleport(new Vector(x, y, z), new QAngle(0, 0, 0), new Vector(0, 0, 0));

        _winTexts.Add(wt);
        _winTextOwner[wt.Index] = viewer.Slot;
    }

    private void ClearWinTitle()
    {
        foreach (var wt in _winTexts)
        {
            try { if (wt != null && wt.IsValid) wt.Remove(); } catch { }
        }
        _winTexts.Clear();
        _winTextOwner.Clear();
    }

    private void OnCheckTransmit(CCheckTransmitInfoList infoList)
    {
        if (_winTexts.Count == 0) return;
        foreach (var (info, player) in infoList)
        {
            if (player == null) continue;
            foreach (var wt in _winTexts)
            {
                if (wt == null || !wt.IsValid) continue;
                if (_winTextOwner.TryGetValue(wt.Index, out var owner) && owner != player.Slot)
                    info.TransmitEntities.Remove(wt);
            }
        }
    }

    // ---------- events ----------

    private HookResult OnBombDefused(EventBombDefused e, GameEventInfo info)
    {
        if (Alive(_mole))
        {
            Pay(_mole, -_cfg.MoleFailPenalty);
            Server.PrintToChatAll($" {Green}[Game]{Default} A CT beat the sleeper, {Yellow}{_mole.PlayerName}{Default}, to it.");
        }
        _roundLive = false;
        return HookResult.Continue;
    }

    private HookResult OnBombExploded(EventBombExploded e, GameEventInfo info)
    {
        if (Alive(_mole))
        {
            Pay(_mole, -_cfg.MoleFailPenalty);
            Server.PrintToChatAll($" {Green}[Game]{Default} The sleeper was {Yellow}{_mole.PlayerName}{Default}. They failed.");
        }
        _roundLive = false;
        return HookResult.Continue;
    }

    private HookResult OnPlayerHurt(EventPlayerHurt e, GameEventInfo info)
    {
        var victim = e.Userid;
        var attacker = e.Attacker;
        if (victim == null || attacker == null || !victim.IsValid || !attacker.IsValid) return HookResult.Continue;
        if (attacker.TeamNum != 2 || victim.TeamNum != 2 || attacker.Slot == victim.Slot) return HookResult.Continue;
        if (_markedSuspect == null || !_markedSuspect.IsValid || victim.Slot != _markedSuspect.Slot) return HookResult.Continue;

        // Compensate for CS2's ~0.33 friendly-fire damage reduction so Ts deal full damage to a marked suspect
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
        bool wasMarkedSuspect = _markedSuspect != null && _markedSuspect.IsValid && victim.Slot == _markedSuspect.Slot;

        // Refund the $3300 CS2 teamkill penalty when a Terrorist kills the majority-voted suspect
        if (wasMarkedSuspect && killer != null && killer.IsValid && killer.TeamNum == 2 && killer.Slot != victim.Slot)
        {
            Pay(killer, 3300);
            killer.PrintToChat($" {Green}[Game]{Default} Suspect eliminated — teamkill penalty refunded.");
        }

        if (victim.TeamNum == 2)
        {
            _suspectVotes.Remove(victim.Slot);
            foreach (var key in _suspectVotes.Where(kv => kv.Value == victim.Slot).Select(kv => kv.Key).ToList())
                _suspectVotes.Remove(key);
            if (wasMarkedSuspect) _markedSuspect = null;
            RecalculateSuspect(announce: false);
        }

        if (_decoy != null && victim.Slot == _decoy.Slot) _decoy = null;

        if (_cfg.RevealToSpectators && _mole != null)
            victim.PrintToChat($" {Green}[Game]{Default} Spectating: the sleeper is {Yellow}{_mole.PlayerName}{Default}.");

        if (_mole == null || victim.Slot != _mole.Slot) return HookResult.Continue;

        _streak = 0;

        if (killer != null && killer.TeamNum == 2 && killer.Slot != _mole.Slot)
        {
            Pay(killer, _cfg.HunterReward);
            killer.PrintToChat($" {Green}[Game]{Default} You found the sleeper. +${_cfg.HunterReward}");

            if (_mode == SleeperMode.Infected && _cfg.InfectionEnabled && _infections < _cfg.MaxInfections)
            {
                _mole = null;
                _host.AddTimer(0.4f, () =>
                {
                    if (!_roundLive || !Alive(killer) || killer.TeamNum != 2) return;
                    _mole = killer;
                    _infections++;
                    Gear(killer);
                    killer.PrintToChat($" {Red}[INFECTED]{Default} The role is yours now. You are the sleeper.");
                    Server.PrintToChatAll($" {Green}[Game]{Default} The sleeper has passed to another T.");
                });
                return HookResult.Continue;
            }
        }

        Server.PrintToChatAll($" {Green}[Game]{Default} The sleeper, {Yellow}{_mole.PlayerName}{Default}, is down. " +
                              $"{LightBlue}CTs must defuse themselves.");
        return HookResult.Continue;
    }

    private HookResult OnPlayerSpawn(EventPlayerSpawn e, GameEventInfo info)
    {
        var p = e.Userid;
        if (p == null) return HookResult.Continue;
        _host.AddTimer(0.25f, () =>
        {
            if (_mole != null && p.IsValid && p.Slot == _mole.Slot) Gear(p);
        });
        return HookResult.Continue;
    }

    private HookResult OnRoundEnd(EventRoundEnd e, GameEventInfo info)
    {
        _roundLive = false;
        _defusing = false;

        if (_cfg.Persist && Alive(_mole)) _nextMole = _mole;
        else _nextMole = null;

        return HookResult.Continue;
    }

    private HookResult OnDisconnect(EventPlayerDisconnect e, GameEventInfo info)
    {
        if (e.Userid == null) return HookResult.Continue;
        int slot = e.Userid.Slot;
        if (_mole != null && slot == _mole.Slot) _mole = null;
        if (_nextMole != null && slot == _nextMole.Slot) _nextMole = null;
        if (_decoy != null && slot == _decoy.Slot) _decoy = null;
        if (_maskedMole != null && slot == _maskedMole.Slot) { _maskedMole = null; _maskedMoleOriginalName = null; }

        _suspectVotes.Remove(slot);
        foreach (var key in _suspectVotes.Where(kv => kv.Value == slot).Select(kv => kv.Key).ToList())
            _suspectVotes.Remove(key);
        if (_markedSuspect != null && slot == _markedSuspect.Slot) _markedSuspect = null;
        RecalculateSuspect(announce: false);

        return HookResult.Continue;
    }

    // ---------- intel ----------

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

    private void CmdHelp(CCSPlayerController p, CommandInfo info)
    {
        string[] lines =
        {
            "!help - Displays all Chat Commands and their functions.",
            "!whoami - Privately tells you your current role (Sleeper, Decoy, Terrorist, or Counter Terrorist).",
            "!jam [T-Side Only] - Blocks CT !intel and !drone commands for 10 seconds on a shared 30-second Terrorist cooldown.",
            "!suspect <name> [T-Side Only] - Lets alive Terrorists vote on a player to lift all friendly-fire penalties against them once a majority agrees.",
            "!intel [CT-Side Only] - Shows the usernames of the Sleeper and the Decoy in a random order without revealing which is which.",
            "!drone [CT-Side Only] - Reveals the Sleeper's current map callout (or reports if they are dead or jammed) on a shared 30-second Counter-Terrorist cooldown."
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

    private void CmdIntel(CCSPlayerController p, CommandInfo info)
    {
        if (p == null || !p.IsValid || p.TeamNum != 3) return;

        if (!_rolesAssigned)
        {
            p.PrintToChat($" {Green}[Game]{Default} Intel is not ready yet.");
            return;
        }

        if (Server.CurrentTime < _jamUntil)
        {
            p.PrintToChat($" {Red}[Game]{Default} Signal jammed.");
            return;
        }

        if (_intelSuspects.Count == 0)
        {
            p.PrintToChat($" {Green}[Game]{Default} No sleeper detected this round.");
            return;
        }

        p.PrintToChat($" {Green}[Game]{Default} Suspects:");
        foreach (var name in _intelSuspects)
            p.PrintToChat($"   - {Yellow}{name}{Default}");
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
            return;
        }

        if (_mole == null || !Alive(_mole))
        {
            p.PrintToChat($" {Green}[Game]{Default} Sleeper is deceased.");
            return;
        }

        var place = FormatPlaceName(P(_mole)?.LastPlaceName);
        p.PrintToChat($" {Green}[Game]{Default} Sleeper spotted near {Yellow}{place}{Default}.");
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

        _jamCooldownUntil = now + 30f;
        _jamUntil = now + 10f;

        foreach (var t in Utilities.GetPlayers().Where(x => x != null && x.IsValid && x.TeamNum == 2))
            t.PrintToChat($" {Green}[Game]{Default} {Yellow}{p.PlayerName}{Default} activated the jammer! CT intel and drone blocked for 10s.");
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
                p.PrintToChat($" {Green}[Game]{Default} Current suspect: {Yellow}{_markedSuspect.PlayerName}{Default}. Usage: !suspect <name>");
            else
                p.PrintToChat($" {Green}[Game]{Default} Usage: !suspect <player name>");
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

        _suspectVotes[p.Slot] = target.Slot;

        int needed = aliveTs.Count / 2 + 1;
        int votes = _suspectVotes.Values.Count(s => s == target.Slot);

        foreach (var t in aliveTs)
            t.PrintToChat($" {Green}[Game]{Default} {Yellow}{p.PlayerName}{Default} suspects {Yellow}{target.PlayerName}{Default} ({votes}/{needed}).");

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

        if (announce && _markedSuspect != null)
        {
            foreach (var t in aliveTs)
                t.PrintToChat($" {Red}[SUSPECT]{Default} {Yellow}{_markedSuspect.PlayerName}{Default} has majority suspicion — friendly-fire penalties against them are lifted!");
        }
    }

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

    // Set to false once everything is confirmed working.
    private const bool DebugLogging = true;

    private static void Log(string msg)
    {
        if (!DebugLogging) return;
        try { Server.PrintToConsole($"[Sleeper] {msg}"); } catch { }
    }

    private static void GearLog(CCSPlayerController p, string msg)
    {
        Log(msg);
        if (!DebugLogging) return;
        try { if (p != null && p.IsValid && !p.IsBot) p.PrintToChat($" [Sleeper debug] {msg}"); } catch { }
    }

    private void Gear(CCSPlayerController p)
    {
        if (p == null || !p.IsValid || !Alive(p)) { Log("Gear skipped: player invalid or dead"); return; }
        var pawn = P(p);
        if (pawn == null) { Log("Gear skipped: no pawn"); return; }

        // Each step is isolated: a failure in one must never stop the other.
        try { ApplyRedGloves(p, pawn); }
        catch (Exception ex) { GearLog(p, $"gloves FAILED: {ex.GetType().Name}: {ex.Message}"); }

        try { ApplySpecialKnife(p, pawn); }
        catch (Exception ex) { GearLog(p, $"knife FAILED: {ex.GetType().Name}: {ex.Message}"); }
    }

    // ---- econ attribute helper ----
    // CS2 has no managed way to add item attributes, so this calls the engine's
    // CAttributeList::SetOrAddAttributeValueByName directly. If a CS2 update breaks the signature the
    // call simply fails once and the paint is skipped (gloves/knife still change model).
    private const string AttrSigWindows = "48 89 4C 24 ? 53 41 55 41 56";
    private const string AttrSigLinux = "55 48 89 E5 41 57 41 56 41 55 49 89 FD 41 54 53 48 89 F3 48 83 EC ? F3 0F 11 85";
    private static MemoryFunctionVoid<nint, string, float> _setAttr;
    private static bool _setAttrBroken;
    private static ulong _nextItemId = 65578;

    private static void SetAttr(CAttributeList list, string name, float value)
    {
        if (_setAttrBroken || list == null) return;
        try
        {
            _setAttr ??= new MemoryFunctionVoid<nint, string, float>(
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? AttrSigWindows : AttrSigLinux);
            _setAttr.Invoke(list.Handle, name, value);
        }
        catch
        {
            _setAttrBroken = true;
        }
    }

    // CounterStrikeSharp blocks some econ fields by default ("FollowCS2ServerGuidelines" in core.json):
    // item id low/high, account id, quality and "initialized". Each is set in its own guarded call so a
    // blocked field never aborts the rest, and the flag below lets us tell the server owner why.
    private static bool _guidelinesBlocked;

    private static void TrySet(Action set)
    {
        try { set(); }
        catch (Exception ex) when (ex.Message.Contains("FollowCS2ServerGuidelines"))
        {
            _guidelinesBlocked = true;
        }
    }

    private static void StampItemId(CEconItemView item, CCSPlayerController p)
    {
        var id = _nextItemId++;
        TrySet(() => item.ItemID = id);
        TrySet(() => item.ItemIDLow = (uint)(id & 0xFFFFFFFF));
        TrySet(() => item.ItemIDHigh = (uint)(id >> 32));
        TrySet(() => item.AccountID = (uint)p.SteamID);
    }

    private const string GloveBodygroup = "first_or_third_person";

    private void ApplyRedGloves(CCSPlayerController p, CCSPlayerPawn pawn)
    {
        var (gloveDefIndex, glovePaintKit) = ResolveRedGloves(_cfg.MoleGloves);

        // Gloves live on the pawn's own EconGloves item (not a wearable entity).
        var item = pawn.EconGloves;
        item.NetworkedDynamicAttributes.Attributes.RemoveAll();
        item.AttributeList.Attributes.RemoveAll();

        item.ItemDefinitionIndex = gloveDefIndex;
        StampItemId(item, p);
        TrySet(() => item.EntityQuality = 3);

        SetAttr(item.NetworkedDynamicAttributes, "set item texture prefab", glovePaintKit);
        SetAttr(item.NetworkedDynamicAttributes, "set item texture seed", 0f);
        SetAttr(item.NetworkedDynamicAttributes, "set item texture wear", 0.001f);
        SetAttr(item.AttributeList, "set item texture prefab", glovePaintKit);
        SetAttr(item.AttributeList, "set item texture seed", 0f);
        SetAttr(item.AttributeList, "set item texture wear", 0.001f);

        TrySet(() => item.Initialized = true);

        if (_guidelinesBlocked)
            GearLog(p, "gloves need blocked item fields. Set \"FollowCS2ServerGuidelines\": false in addons/counterstrikesharp/configs/core.json and restart.");
        GearLog(p, $"gloves set: def {gloveDefIndex}, paint {glovePaintKit}, paintAttrOk={!_setAttrBroken}");
        unchecked { pawn.EconGlovesChanged++; }
        Dirty(pawn, "CCSPlayerPawn", "m_EconGloves");
        Dirty(pawn, "CCSPlayerPawn", "m_nEconGlovesChanged");

        // Hide the agent's built-in hands (choice 1), otherwise the econ gloves never show.
        // Going through 0 first forces the change to be sent to clients.
        pawn.AcceptInput("SetBodygroup", value: $"{GloveBodygroup},0");
        _host.AddTimer(0.2f, () =>
        {
            if (p == null || !p.IsValid || !Alive(p)) return;
            var pw = P(p);
            if (pw == null || !pw.IsValid) return;
            pw.AcceptInput("SetBodygroup", value: $"{GloveBodygroup},1");
        });
    }

    private static CBasePlayerWeapon FindKnife(CCSPlayerPawn pawn)
    {
        var weapons = pawn?.WeaponServices?.MyWeapons;
        if (weapons == null) return null;
        foreach (var handle in weapons)
        {
            var wep = handle.Value;
            if (wep != null && wep.IsValid &&
                (wep.DesignerName.StartsWith("weapon_knife", StringComparison.OrdinalIgnoreCase) ||
                 wep.DesignerName.StartsWith("weapon_bayonet", StringComparison.OrdinalIgnoreCase)))
                return wep;
        }
        return null;
    }

    private void ApplySpecialKnife(CCSPlayerController p, CCSPlayerPawn pawn)
    {
        var (_, knifeDefIndex) = ResolveSpecialKnife(_cfg.MoleKnife);

        // Reuse the knife the player already has (swapping it in place avoids racing with a deleted
        // entity); only give one if they have none.
        if (FindKnife(pawn) == null) p.GiveNamedItem("weapon_knife");

        _host.AddTimer(0.15f, () =>
        {
            try
            {
                if (p == null || !p.IsValid || !Alive(p)) return;
                var currentPawn = P(p);
                var knife = FindKnife(currentPawn);
                if (knife == null) { GearLog(p, "knife FAILED: no knife entity found"); return; }

                var item = knife.AttributeManager.Item;
                var before = item.ItemDefinitionIndex;
                knife.AcceptInput("ChangeSubclass", value: knifeDefIndex.ToString());

                item.ItemDefinitionIndex = knifeDefIndex;
                TrySet(() => item.EntityQuality = 3);
                StampItemId(item, p);
                item.AttributeList.Attributes.RemoveAll();
                item.NetworkedDynamicAttributes.Attributes.RemoveAll();
                TrySet(() => item.Initialized = true);
                Dirty(knife, "CEconEntity", "m_AttributeManager");

                GearLog(p, $"knife set: {knife.DesignerName} def {before} -> {knifeDefIndex}");

                // Re-deploy so the viewmodel loads the new model (humans only; bots can't run this).
                if (!p.IsBot)
                {
                    p.ExecuteClientCommand("slot1");
                    _host.AddTimer(0.1f, () =>
                    {
                        if (p != null && p.IsValid && Alive(p)) p.ExecuteClientCommand("slot3");
                    });
                }
            }
            catch (Exception ex)
            {
                GearLog(p, $"knife FAILED: {ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    private static (ushort defIndex, int paintKit) ResolveRedGloves(string configured)
    {
        var key = configured?.Trim().ToLowerInvariant() ?? "";
        return key switch
        {
            var s when s.Contains("sport") => (5030, 10075),       // Sport Gloves | Scarlet Shamagh (red)
            var s when s.Contains("moto") => (5033, 10079),        // Moto Gloves | Blood Pressure (red)
            var s when s.Contains("slick") || s.Contains("driver") => (5031, 10069), // Driver Gloves | Rezan the Red
            var s when s.Contains("bloodhound") => (5027, 10006),  // Bloodhound Gloves | Crimson Web
            var s when s.Contains("handwrap") || s.Contains("leather") => (5032, 10053), // Hand Wraps | Slaughter (red)
            var s when s.Contains("brokenfang") => (4725, 10085),  // Broken Fang Gloves | Needle Point (red)
            _ => (5034, 10033)                                     // Specialist Gloves | Crimson Kimono (bright red)
        };
    }

    private static (string designer, ushort defIndex) ResolveSpecialKnife(string configured)
    {
        var key = configured?.Trim().ToLowerInvariant() ?? "";
        return key switch
        {
            var s when s.Contains("talon") || s.Contains("widowmaker") => ("weapon_knife_talon", 523),
            var s when s.Contains("kukri") => ("weapon_knife_kukri", 526),
            var s when s.Contains("butterfly") => ("weapon_knife_butterfly", 515),
            var s when s.Contains("m9") => ("weapon_knife_m9_bayonet", 508),
            var s when s.Contains("bayonet") => ("weapon_bayonet", 500),
            var s when s.Contains("flip") => ("weapon_knife_flip", 505),
            var s when s.Contains("gut") => ("weapon_knife_gut", 506),
            var s when s.Contains("skeleton") => ("weapon_knife_skeleton", 525),
            var s when s.Contains("stiletto") => ("weapon_knife_stiletto", 522),
            var s when s.Contains("ursus") => ("weapon_knife_ursus", 519),
            var s when s.Contains("nomad") => ("weapon_knife_nomad", 521),
            var s when s.Contains("paracord") => ("weapon_knife_paracord", 517),
            var s when s.Contains("bowie") => ("weapon_knife_survival_bowie", 514),
            var s when s.Contains("tactical") || s.Contains("huntsman") => ("weapon_knife_tactical", 509),
            var s when s.Contains("falchion") => ("weapon_knife_falchion", 512),
            var s when s.Contains("push") || s.Contains("shadow") => ("weapon_knife_push", 516),
            _ => ("weapon_knife_karambit", 507) // Curved Karambit by default
        };
    }

    private void StopDefuse(string hud)
    {
        _defusing = false;
        _progress = 0;
        ReleaseDefuser(_mole, P(_mole));
        EmitWorld("c4.cleardefuse");
        if (!string.IsNullOrEmpty(hud) && _mole != null) _mole.PrintToCenterHtml(hud);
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

    private static void Emit(CCSPlayerController p, string sound)
    {
        try { p.EmitSound(sound); } catch { }
    }

    private void Pay(CCSPlayerController p, int amount)
    {
        if (p.InGameMoneyServices == null) return;
        p.InGameMoneyServices.Account = Math.Max(0, p.InGameMoneyServices.Account + amount);
        Utilities.SetStateChanged(p, "CCSPlayerController", "m_pInGameMoneyServices");
    }
}
