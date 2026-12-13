using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Utils;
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

    // ---- round-end banner (point_worldtext) ----
    private sealed class Part { public CPointWorldText Ent; public float X, Y, Depth; }
    private sealed class Banner
    {
        public CCSPlayerController Owner;
        public readonly List<Part> Parts = new();
    }
    private readonly List<Banner> _banners = new();
    private float _bannerUntil;
    private string _bannerFallbackHtml = "";
    private bool _moleWonRound;
    private readonly Dictionary<int, float> _duckCmdAt = new();

    // Tuning knobs (also adjustable live with:  !bannertest yaw roll pitch scale chars distance up)
    private static float BannerYawOffset = -90f;   // if the banner faces sideways/backwards, change this (try 90, 0, 180)
    private static float BannerRollOffset = 0f;    // if it lies flat or is upside down, try 90 / -90 / 180
    private static float BannerPitchOffset = 0f;
    private static float BannerScale = 1f;         // overall size
    private static int   BannerPlateChars = 9;     // plate width, in block characters
    private static float BannerDistance = 70f;     // units in front of the eyes
    private static float BannerUp = 26f;           // how far above screen centre
    private const float BannerEyeHeight = 62f;
    private const string BannerFont = "Stratum2 Bold";   // CS2's UI font; falls back to default if missing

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
        _host.RegisterEventHandler<EventCsWinPanelRound>(OnWinPanel, HookMode.Pre);
        _host.RegisterEventHandler<EventRoundEnd>(OnRoundEndPre, HookMode.Pre);
        _host.RegisterEventHandler<EventRoundMvp>(OnRoundMvp, HookMode.Pre);
        _host.RegisterListener<Listeners.CheckTransmit>(OnCheckTransmit);

        _host.AddCommand("whoami", "Are you the mole?", CmdWhoAmI);
        _host.AddCommand("board", "Mole leaderboard.", (p, i) => PrintBoardTo(p));
        _host.AddCommand("bannertest", "Preview the round-end banner. Remove before release.", CmdBannerTest);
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
        _defusing = false; _decoyLocked = false; _decoyBarActive = false;
        _moleWonRound = false;
        ClearBanners();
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

        TickBanners();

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

        AnonMvp();
        _nextMole = _mole;

        // hide the stock "round won/lost" panel and show ours instead
        _moleWonRound = true;
        ShowBanner("MOLE WINS", "The mole defused the bomb.", "#329357", "#ffffff", 5f);

        Utilities.GetGameRules()?.TerminateRound(5f, RoundEndReason.BombDefused);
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

    // ---------- native defuse look + defuser movement lock ----------

    // Drives the same progress bar a CT sees (pawn-side progress bar + defusing flag).
    // The bar length is a whole number of seconds, so DefuseTime is rounded for display only.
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

    // Runs every tick while defusing.
    // Crouch: the CLIENT is told to hold +duck, so its own usercmds carry the crouch and the
    // animation stays smooth (writing server-side button bits fights the real input = stutter).
    // Freeze: velocity modifier 0 -> no walking, no per-tick teleport.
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

    // ---------- round-end banner ----------
    //
    // The stock "ROUND WON / LOST" panel and the MVP card are client-side UI. The server can hide
    // them (below) but cannot change their text or skin, so the replacement is drawn in the world,
    // glued to each player's view, styled to match: framed panel, spaced caps, subtitle, MVP-style card.

    private HookResult OnWinPanel(EventCsWinPanelRound e, GameEventInfo info) => HideNative(info);
    private HookResult OnRoundEndPre(EventRoundEnd e, GameEventInfo info) => HideNative(info);
    private HookResult OnRoundMvp(EventRoundMvp e, GameEventInfo info) => HideNative(info);

    // Only on a mole win. If you see side effects on the client (stuck HUD state), remove the
    // OnRoundEndPre registration in Load(); the win-panel and MVP hooks alone are the safer pair.
    private HookResult HideNative(GameEventInfo info)
    {
        if (!_moleWonRound) return HookResult.Continue;
        info.DontBroadcast = true;
        return HookResult.Changed;
    }

    private void CmdBannerTest(CCSPlayerController p, CommandInfo info)
    {
        if (p == null || !p.IsValid) return;

        float Arg(int i, float cur) =>
            info.ArgCount > i && float.TryParse(info.GetArg(i), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : cur;

        BannerYawOffset = Arg(1, BannerYawOffset);
        BannerRollOffset = Arg(2, BannerRollOffset);
        BannerPitchOffset = Arg(3, BannerPitchOffset);
        BannerScale = Arg(4, BannerScale);
        BannerPlateChars = (int)Arg(5, BannerPlateChars);
        BannerDistance = Arg(6, BannerDistance);
        BannerUp = Arg(7, BannerUp);

        p.PrintToChat($" {Green}[SLEEPER]{Default} banner: yaw={BannerYawOffset} roll={BannerRollOffset} pitch={BannerPitchOffset} " +
                      $"scale={BannerScale} chars={BannerPlateChars} dist={BannerDistance} up={BannerUp}");
        ShowBanner("MOLE WINS", "The mole defused the bomb.", "#329357", "#ffffff", 8f, p);
    }

    private void ShowBanner(string title, string subtitle, string bgHex, string fgHex, float seconds,
                            CCSPlayerController onlyFor = null)
    {
        ClearBanners();
        _bannerUntil = Server.CurrentTime + seconds;
        _bannerFallbackHtml = $"<font color='{fgHex}' class='fontSize-xl'><b>{title}</b></font>";

        var bg = ParseHex(bgHex);
        var fg = ParseHex(fgHex);

        foreach (var p in Utilities.GetPlayers())
        {
            if (p == null || !p.IsValid || p.IsHLTV) continue;
            if (onlyFor != null && p.Slot != onlyFor.Slot) continue;
            if (!Alive(p) || P(p) == null) continue;

            var b = BuildBanner(p, title, subtitle, bg, fg);
            if (b != null) _banners.Add(b);
        }

        TickBanners();
    }

    private static Banner BuildBanner(CCSPlayerController owner, string title, string subtitle,
                                      System.Drawing.Color bg, System.Drawing.Color fg)
    {
        var b = new Banner { Owner = owner };
        float s = BannerScale;

        var frameCol = System.Drawing.Color.FromArgb(255, bg.R * 55 / 100, bg.G * 55 / 100, bg.B * 55 / 100);
        var navy = System.Drawing.Color.FromArgb(255, 0x17, 0x47, 0x6f);
        var gold = System.Drawing.Color.FromArgb(255, 0xe8, 0xb8, 0x4a);

        string Blocks(int n) => new string('\u2588', Math.Max(1, n));

        // title in the same spaced-caps look as the stock panel:  »  M O L E   W I N S  «
        var sb = new StringBuilder("\u00BB    ");
        foreach (var ch in title.ToUpperInvariant()) sb.Append(ch == ' ' ? "  " : ch + " ");
        sb.Append("   \u00AB");

        float cardY = BannerUp - 14f;

        // panel
        Add(b, Blocks(BannerPlateChars + 1), 165f * s, frameCol, 0, BannerUp, 1.0f, null);
        Add(b, Blocks(BannerPlateChars),     150f * s, bg,       0, BannerUp, 0.5f, null);
        Add(b, sb.ToString(),                 80f * s, fg,       0, BannerUp + 0.6f * s, 0f, BannerFont);
        Add(b, subtitle,                      30f * s, fg,       0, BannerUp - 3.8f * s, 0f, BannerFont);

        // MVP-style card: anonymous Terrorist badge instead of a player
        Add(b, Blocks(BannerPlateChars + 1), 110f * s, navy, 0, cardY, 0.5f, null);
        Add(b, "T",                          120f * s, gold, -BannerPlateChars * 1.45f, cardY, 0f, BannerFont);
        Add(b, "MVP",                         32f * s, fg,   -BannerPlateChars * 0.45f, cardY + 1.8f * s, 0f, BannerFont);
        Add(b, "TERRORIST",                   55f * s, fg,    BannerPlateChars * 0.2f, cardY - 0.2f * s, 0f, BannerFont);

        return b.Parts.Count > 0 ? b : null;
    }

    private static void Add(Banner b, string msg, float fontSize, System.Drawing.Color color,
                            float x, float y, float depth, string font)
    {
        var t = Utilities.CreateEntityByName<CPointWorldText>("point_worldtext");
        if (t == null) return;

        t.MessageText = msg;
        t.Enabled = true;
        t.Fullbright = true;
        t.FontSize = fontSize;
        t.Color = color;
        t.WorldUnitsPerPx = 0.07f;
        if (!string.IsNullOrEmpty(font)) t.FontName = font;
        t.JustifyHorizontal = PointWorldTextJustifyHorizontal_t.POINT_WORLD_TEXT_JUSTIFY_HORIZONTAL_CENTER;
        t.JustifyVertical = PointWorldTextJustifyVertical_t.POINT_WORLD_TEXT_JUSTIFY_VERTICAL_CENTER;
        t.ReorientMode = PointWorldTextReorientMode_t.POINT_WORLD_TEXT_REORIENT_NONE; // we aim it ourselves
        t.DispatchSpawn();

        b.Parts.Add(new Part { Ent = t, X = x, Y = y, Depth = depth });
    }

    private static System.Drawing.Color ParseHex(string hex)
    {
        hex = hex.TrimStart('#');
        return System.Drawing.Color.FromArgb(255,
            Convert.ToInt32(hex.Substring(0, 2), 16),
            Convert.ToInt32(hex.Substring(2, 2), 16),
            Convert.ToInt32(hex.Substring(4, 2), 16));
    }

    // Keeps every banner piece locked to its owner's view each tick (no flicker).
    private void TickBanners()
    {
        if (_banners.Count == 0 && string.IsNullOrEmpty(_bannerFallbackHtml)) return;

        if (Server.CurrentTime >= _bannerUntil) { ClearBanners(); return; }

        foreach (var b in _banners)
        {
            var pawn = P(b.Owner);
            if (pawn?.AbsOrigin == null || pawn.Health <= 0) continue;

            const float rad = MathF.PI / 180f;
            float pitch = pawn.EyeAngles.X * rad;
            float yawDeg = pawn.EyeAngles.Y;
            float yaw = yawDeg * rad;

            // forward (full), right (horizontal), up (world)
            float fx = MathF.Cos(pitch) * MathF.Cos(yaw);
            float fy = MathF.Cos(pitch) * MathF.Sin(yaw);
            float fz = -MathF.Sin(pitch);
            float rx = MathF.Sin(yaw), ry = -MathF.Cos(yaw);

            float ox = pawn.AbsOrigin.X, oy = pawn.AbsOrigin.Y, oz = pawn.AbsOrigin.Z + BannerEyeHeight;
            var ang = new QAngle(BannerPitchOffset, yawDeg + BannerYawOffset, BannerRollOffset);

            foreach (var part in b.Parts)
            {
                if (part.Ent is not { IsValid: true }) continue;
                float d = BannerDistance + part.Depth;
                float x = part.X * BannerScale;
                float y = part.Y;
                part.Ent.Teleport(new Vector(ox + fx * d + rx * x,
                                             oy + fy * d + ry * x,
                                             oz + fz * d + y), ang, null);
            }
        }

        // Dead players who can't see anyone's banner get a plain text fallback.
        foreach (var p in Utilities.GetPlayers())
        {
            if (p == null || !p.IsValid || p.IsHLTV || Alive(p)) continue;
            if (_banners.Any(b => CanSee(p, b))) continue;
            try { p.PrintToCenterHtml(_bannerFallbackHtml); } catch { }
        }
    }

    private void ClearBanners()
    {
        foreach (var b in _banners)
            foreach (var part in b.Parts)
            {
                try { if (part.Ent is { IsValid: true }) part.Ent.Remove(); } catch { }
            }
        _banners.Clear();
        _bannerFallbackHtml = "";
    }

    private bool CanSee(CCSPlayerController viewer, Banner b)
    {
        if (viewer == null || b.Owner == null) return false;
        if (viewer.Slot == b.Owner.Slot) return true;
        try
        {
            var ownerPawn = P(b.Owner);
            var targetIdx = viewer.Pawn?.Value?.ObserverServices?.ObserverTarget.Index;
            return ownerPawn != null && targetIdx.HasValue && targetIdx.Value == ownerPawn.Index;
        }
        catch { return false; }
    }

    // Each banner is only sent to its owner (and to anyone spectating that owner).
    private void OnCheckTransmit(CCheckTransmitInfoList infoList)
    {
        if (_banners.Count == 0) return;

        foreach ((CCheckTransmitInfo info, CCSPlayerController viewer) in infoList)
        {
            if (viewer == null) continue;
            foreach (var b in _banners)
            {
                if (CanSee(viewer, b)) continue;
                foreach (var part in b.Parts)
                    if (part.Ent is { IsValid: true }) info.TransmitEntities.Remove(part.Ent);
            }
        }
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
