using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Utils;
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
    private float _lastTick;
    private bool _roundLive;
    private readonly Dictionary<ulong, MoleStats> _stats = new();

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
        _host.RegisterEventHandler<EventRoundEnd>(OnRoundEnd);
        _host.RegisterEventHandler<EventPlayerDisconnect>(OnDisconnect);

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
        if (_pendingMode.HasValue && _pendingMode.Value != _mode)
        {
            _mode = _pendingMode.Value;
            _cfg.ApplyModePreset(_mode);
            SleeperConfig.Save(_host.ModuleDirectory, _cfg);
            _pendingMode = null;
            Server.PrintToChatAll($" {Green}[SLEEPER]{Default} Ruleset is now {Yellow}{_mode.ToString().ToLowerInvariant()}{Default}.");
        }

        _mole = null; _decoy = null; _progress = 0; _decoyProgress = 0;
        _defusing = false; _decoyLocked = false;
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
            Emit(_mole, "Player.Defuser.StartDefuse");
        }

        Pin(_mole);

        float needed = _cfg.DefuseTime;
        _progress += delta;

        _mole.PrintToCenterHtml(DefuseHud(_progress, needed));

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

        if (!engaged) { _decoyLocked = false; return; }
        if (_decoyLocked) return;

        Pin(_decoy);
        _decoyProgress += delta;
        _decoy.PrintToCenterHtml(DefuseHud(_decoyProgress, _cfg.DecoyCap));

        if (_decoyProgress < _cfg.DecoyCap) return;

        _decoyProgress = 0;
        _decoyLocked = true;
        _decoy.PrintToCenterHtml("<br><br><br><br><br><br><br><br><font color='#ff5252'><b>DEFUSE FAILED</b></font><br><font class='fontSize-s'>You are the decoy.</font>");

        foreach (var t in Utilities.GetPlayers().Where(p => p.TeamNum == 2))
            t.PrintToChat($" {Orange}[DECOY]{Default} A defuse just failed. It was a decoy.");
    }

    private void CompleteDefuse()
    {
        _roundLive = false;
        _defusing = false;
        _progress = 0;
        Unpin(_mole);

        Emit(_mole, "Player.Defuser.DefuseSuccess");
        Pay(_mole, _cfg.MoleReward);
        _streak++;
        Stat(_mole).Defuses++;

        foreach (var ct in Utilities.GetPlayers().Where(p => p.TeamNum == 3))
            Pay(ct, _cfg.CtHelperReward);

        AnonMvp();
        _nextMole = _mole;

        var banner =
            "<div style='display:flex;justify-content:center;margin-top:-200px;'>" +
              "<div style='background-color:#329357;padding:14px 56px;'>" +
                "<font color='#ffffff' class='fontSize-xl'><b>MOLE WINS</b></font>" +
              "</div>" +
            "</div>";

        ShowBanner(banner);
        _host.AddTimer(2.6f, () => ShowBanner(banner));

        Utilities.GetGameRules()?.TerminateRound(5f, RoundEndReason.BombDefused);
    }

    private void ShowBanner(string banner)
    {
        foreach (var p in Utilities.GetPlayers())
        {
            try { p.PrintToCenterHtml(banner); } catch { }
        }
    }

    private void AnonMvp()
    {
        try
        {
            var ts = Utilities.GetPlayers().Where(p => p.TeamNum == 2 && p.Slot != _mole.Slot).ToList();
            if (ts.Count == 0) return;

            var face = ts[Random.Shared.Next(ts.Count)];
            face.MVPs += 1;
            Utilities.SetStateChanged(face, "CCSPlayerController", "m_iMVPs");

            if (_mole.MVPs > 0)
            {
                _mole.MVPs -= 1;
                Utilities.SetStateChanged(_mole, "CCSPlayerController", "m_iMVPs");
            }
        }
        catch { }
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
        return HookResult.Continue;
    }

    private HookResult OnDisconnect(EventPlayerDisconnect e, GameEventInfo info)
    {
        if (e.Userid == null) return HookResult.Continue;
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

    private static void Pin(CCSPlayerController p)
    {
        try
        {
            var pawn = P(p);
            if (pawn == null) return;
            pawn.AbsVelocity = new Vector(0f, 0f, 0f);
            pawn.Ducking = true;
            Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_bDucking");
        }
        catch { }
    }

    private static void Unpin(CCSPlayerController p)
    {
        try
        {
            var pawn = P(p);
            if (pawn == null) return;
            pawn.Ducking = false;
            Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_bDucking");
        }
        catch { }
    }

    private static string DefuseHud(float progress, float needed)
    {
        int pct = (int)Math.Clamp(progress / needed * 100, 0, 100);
        var ts = TimeSpan.FromSeconds(Math.Max(0, needed - progress));
        string clock = $"00:{ts.Seconds:00}.{ts.Milliseconds:000}";

        return "<br><br><br><br><br><br><br><br>" +
            "<div style='display:flex;align-items:center;background-color:#1c1c1cdd;border-top:3px solid #e8b53a;padding:12px 18px;width:470px;'>" +
              "<div style='width:44px;height:44px;border-radius:50%;border:3px solid #e8b53a;margin-right:14px;overflow:hidden;position:relative;flex-shrink:0;'>" +
                $"<div style='position:absolute;left:0;bottom:0;width:100%;height:{pct}%;background-color:#e8b53a66;'></div>" +
                "<div style='position:absolute;left:0;top:0;width:100%;height:100%;display:flex;align-items:center;justify-content:center;'>" +
                  "<font color='#ffffff' class='fontSize-m'>✂</font>" +
                "</div>" +
              "</div>" +
              "<div style='flex:1;'><font color='#ffffff' class='fontSize-m'><b>You are defusing the bomb.</b></font></div>" +
              $"<div><font color='#ffffff' class='fontSize-m'>{clock}</font></div>" +
            "</div>";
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
        if (_mole != null)
        {
            Emit(_mole, "Player.Defuser.DefuseStopped");
            Unpin(_mole);
        }
        if (!string.IsNullOrEmpty(hud) && _mole != null) _mole.PrintToCenterHtml(hud);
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
