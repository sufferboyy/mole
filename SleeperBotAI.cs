using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Utils;
using System.Text;
using static CounterStrikeSharp.API.Modules.Utils.ChatColors;

namespace Sleeper;

public sealed class SleeperBotAI
{
    private readonly BasePlugin _host;
    private readonly SleeperEngine _engine;
    private readonly SleeperConfig _cfg;

    private int _roundGen;
    private bool _isWarmup;
    private bool _freezeActive;
    private float _livePlayStartTime;
    private float _rolesAssignedTime;
    private bool _rolesReady;
    private bool _sleeperEliminated;

    // Shared caches updated on throttled intervals
    private float _nextCacheTime;
    private float _nextCombatTime;
    private readonly List<Vector> _bombSites = new();
    private int _cachedCarrierSlot = -1;
    private Vector _carrierSpawnPos;
    private float _carrierHoverCheckTime;

    // Lightweight walkable nav graph learned from player/bot movement (persists per map)
    private string _navMapName = "";
    private readonly List<Vector> _navNodes = new();
    private readonly List<string> _navPlaces = new();
    private readonly List<List<int>> _navAdj = new();
    private readonly Dictionary<string, Vector> _placeCenters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _placeCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, int> _lastPlayerNode = new();
    private float _nextNavSampleTime;

    // Bomb & combat tracking
    private bool _bombPlanted;
    private float _bombPlantedTime;
    private bool _bombStolenThisRound;
    private int _bombStolenFromSlot = -1;
    private int _bombStolenBySlot = -1;
    private float _bombStolenTime;
    private float _moleDefuseStartedAt = -1f;

    // Per-bot personalities (keyed by PlayerName so bots stay consistent across rounds)
    private readonly Dictionary<string, BotPersonality> _personalities = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, BotMemory> _memories = new();

    // Active button-hold overrides (replaces PlayerButtons.Use for bots)
    private readonly HashSet<int> _holdingUseSlots = new();

    // Team-wide pacing & deduplication
    private float _lastTChatAt = -99f;
    private float _lastCtChatAt = -99f;
    private bool _tGloveCalloutDone;
    private bool _ctGloveCalloutDone;
    private readonly HashSet<int> _tHoverCalloutSlots = new();
    private readonly HashSet<int> _ctClearedCalloutSlots = new();
    private readonly Dictionary<(int obsSlot, int targetSlot), float> _lastActiveHoverAt = new();

    // Vote pacing & anti-chainkill guards
    private int _voteCycleId;
    private float _lastTVoteTime = -99f;
    private float _nextTeamVoteAllowedAt;
    private float _nextVoteAfterKillAt;
    private int _innocentKillsCount;
    private float _innocentKillPenalty;
    private float _markedSuspectFireReadyAt;
    private int _lastMarkedSuspectSlot = -1;

    // Sleeper round plan
    private enum SleeperPlan { BlendUntilPlant, StealAndPlant }
    private SleeperPlan _sleeperPlan = SleeperPlan.BlendUntilPlant;
    private float _sleeperPlantDelay;
    private float _sleeperNextDefuseTry;
    private float _sleeperScanYawBase;
    private bool _sleeperScanInit;
    private float _sleeperCarriedBombSince = -1f;
    private float _sleeperStealHoverSince = -1f;
    private float _sleeperStealReadyAt;
    private readonly List<Vector> _sleeperPath = new();
    private float _sleeperNextPathTime;

    // Decoy round plan
    private int _decoyMaxAttempts = 1;
    private int _decoyAttemptsUsed;
    private float _decoyNextTry;
    private float _decoyCurrentHoldEnd;
    private bool _decoyAttemptIsFull;
    private bool _decoyCurrentlyHolding;
    private float _decoyHoldStartedAt;
    private float _decoyRetreatUntil;
    private Vector _decoyRetreatFrom;
    private readonly List<Vector> _decoyPath = new();
    private float _decoyNextPathTime;

    // Shared CT / T awareness
    private readonly HashSet<int> _damagedCtSlots = new();
    private readonly Dictionary<int, (int killerSlot, float time)> _pendingBotKills = new();
    private float _nextTeamJamAllowedCheck;
    private bool _ctMeetSentThisRound;
    private bool _ctMeetInFlight;
    private float _ctNextMeetTry;
    private string _activeMeetLocation;
    private Vector _activeMeetPos;
    private float _activeMeetUntil;
    private readonly HashSet<int> _ctMeetArrivedTs = new();

    // Recipient bot state (only the recipient bot paths to the callout; CT bots stay put)
    private int _recipientMeetSlot = -1;
    private Vector _recipientMeetPos;
    private float _recipientMeetUntil;
    private float _recipientMeetArrivedAt = -1f;

    private float _ctNextDroneTry;
    private bool _ctDroneInFlight;
    private readonly List<string> _sharedDronePlaces = new();
    private int _sharedDroneDeceasedCount;
    private bool _sharedDroneAllDead;
    private float _sharedDroneTime = -1f;
    private int _ctTakeoverDefuserSlot = -1;
    private float _ctTakeoverProgress;
    private bool _ctTakeoverBarActive;
    private float _ctTakeoverBreakOffUntil;
    private float _lastDroneReadoutForT = -1f;

    // Stuck-detection per bot slot
    private readonly Dictionary<int, StuckState> _stuck = new();

    // Common callout shorthands expanded before fuzzy matching
    private static readonly Dictionary<string, string> MeetAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a"] = "bombsite a",
        ["a site"] = "bombsite a",
        ["site a"] = "bombsite a",
        ["b"] = "bombsite b",
        ["b site"] = "bombsite b",
        ["site b"] = "bombsite b",
        ["mid"] = "middle",
        ["mid doors"] = "middle",
        ["long"] = "long doors",
        ["a long"] = "long doors",
        ["long a"] = "long doors",
        ["tuns"] = "tunnels",
        ["tun"] = "tunnels",
        ["cat"] = "catwalk",
        ["ct"] = "ct spawn",
        ["t"] = "t spawn",
        ["apps"] = "apartments",
        ["app"] = "apartments",
        ["bannana"] = "banana",
        ["short"] = "short"
    };

    private sealed class BotPersonality
    {
        public float ReactionTime;   // 0.30 - 0.90s
        public float Chattiness;     // 0.15 - 0.85
        public float Paranoia;       // 0.20 - 0.85
        public float Caution;        // 0.25 - 0.95
        public float Attention;      // 0.25 - 0.90
    }

    private sealed class BotMemory
    {
        public float NextGloveCheckTime;
        public float NextVoteCheckTime;
        public float NextAttackTime;

        // T memory
        public readonly Dictionary<int, float> Suspicion = new();
        public readonly Dictionary<int, float> CarrierHoverTime = new();
        public readonly HashSet<int> ClearedDecoys = new();
        public bool SpottedGlovesOnce;
        public bool ConfirmedGloves;
        public int LastVotedCycleId = -1;
        public int LastVotedSlot = -1;
        public bool HasPlannedStolenNotice;

        // CT memory
        public readonly HashSet<int> ClearedPlainSlots = new();
        public readonly HashSet<int> CheckedGloveSlots = new();
        public int BelievedSleeperSlot = -1;
        public bool SleeperKnownDead;
        public readonly List<string> KnownDronePlaces = new();
        public float KnownDroneTime = -1f;
        public float AimAcquiredAt = -1f;
        public int CurrentTargetSlot = -1;
    }

    private sealed class StuckState
    {
        public Vector LastPos;
        public float LastCheckTime;
        public float YieldUntil;
        public float SlideUntil;
        public int SlideStep;
        public int StuckCount;
    }

    public SleeperBotAI(BasePlugin host, SleeperEngine engine, SleeperConfig cfg)
    {
        _host = host;
        _engine = engine;
        _cfg = cfg;
    }

    // ---------- lifecycle hooks ----------

    public void OnRoundStart(bool isWarmup = false)
    {
        _roundGen++;
        _isWarmup = isWarmup;
        _freezeActive = true;
        _livePlayStartTime = 0f;
        _rolesAssignedTime = 0f;
        _rolesReady = false;
        _sleeperEliminated = false;

        string map = "";
        try { map = Server.MapName ?? ""; } catch { }
        if (!string.Equals(map, _navMapName, StringComparison.OrdinalIgnoreCase))
        {
            _navMapName = map;
            _navNodes.Clear();
            _navPlaces.Clear();
            _navAdj.Clear();
            _placeCenters.Clear();
            _placeCounts.Clear();
        }
        _lastPlayerNode.Clear();
        _nextNavSampleTime = 0f;

        _nextCacheTime = 0f;
        _nextCombatTime = 0f;
        _cachedCarrierSlot = -1;
        _carrierSpawnPos = null;
        _carrierHoverCheckTime = 0f;
        _bombSites.Clear();
        CacheBombSites();

        _bombPlanted = false;
        _bombPlantedTime = 0f;
        _bombStolenThisRound = false;
        _bombStolenFromSlot = -1;
        _bombStolenBySlot = -1;
        _bombStolenTime = 0f;
        _moleDefuseStartedAt = -1f;

        _memories.Clear();
        _holdingUseSlots.Clear();
        _damagedCtSlots.Clear();
        _pendingBotKills.Clear();
        _stuck.Clear();

        _lastTChatAt = -99f;
        _lastCtChatAt = -99f;
        _tGloveCalloutDone = false;
        _ctGloveCalloutDone = false;
        _tHoverCalloutSlots.Clear();
        _ctClearedCalloutSlots.Clear();
        _lastActiveHoverAt.Clear();

        _voteCycleId = 0;
        _lastTVoteTime = -99f;
        _nextTeamVoteAllowedAt = 0f;
        _nextVoteAfterKillAt = 0f;
        _innocentKillsCount = 0;
        _innocentKillPenalty = 0f;
        _markedSuspectFireReadyAt = 0f;
        _lastMarkedSuspectSlot = -1;

        _sleeperPlan = Random.Shared.Next(2) == 0 ? SleeperPlan.BlendUntilPlant : SleeperPlan.StealAndPlant;
        _sleeperPlantDelay = 1.5f + (float)Random.Shared.NextDouble() * 2.0f;
        _sleeperNextDefuseTry = 0f;
        _sleeperScanInit = false;
        _sleeperCarriedBombSince = -1f;
        _sleeperStealHoverSince = -1f;
        _sleeperStealReadyAt = float.MaxValue;
        _sleeperPath.Clear();
        _sleeperNextPathTime = 0f;

        _decoyMaxAttempts = Random.Shared.Next(2) == 0 ? 1 : 2;
        _decoyAttemptsUsed = 0;
        _decoyNextTry = 0f;
        _decoyCurrentHoldEnd = 0f;
        _decoyAttemptIsFull = false;
        _decoyCurrentlyHolding = false;
        _decoyHoldStartedAt = 0f;
        _decoyRetreatUntil = 0f;
        _decoyRetreatFrom = null;
        _decoyPath.Clear();
        _decoyNextPathTime = 0f;

        _nextTeamJamAllowedCheck = float.MaxValue;
        _ctMeetSentThisRound = false;
        _ctMeetInFlight = false;
        _ctNextMeetTry = float.MaxValue;
        _activeMeetLocation = null;
        _activeMeetPos = null;
        _activeMeetUntil = 0f;
        _ctMeetArrivedTs.Clear();
        _recipientMeetSlot = -1;
        _recipientMeetPos = null;
        _recipientMeetUntil = 0f;
        _recipientMeetArrivedAt = -1f;

        _ctNextDroneTry = float.MaxValue;
        _ctDroneInFlight = false;
        _sharedDronePlaces.Clear();
        _sharedDroneDeceasedCount = 0;
        _sharedDroneAllDead = false;
        _sharedDroneTime = -1f;
        _ctTakeoverDefuserSlot = -1;
        _ctTakeoverProgress = 0f;
        _ctTakeoverBarActive = false;
        _ctTakeoverBreakOffUntil = 0f;
        _lastDroneReadoutForT = -1f;
    }

    public void OnFreezeEnd()
    {
        if (_isWarmup) return;
        _freezeActive = false;
        _livePlayStartTime = Server.CurrentTime;
        _carrierSpawnPos = null;
        _nextTeamJamAllowedCheck = _livePlayStartTime + 12.0f + (float)Random.Shared.NextDouble() * 8.0f;
        _sleeperStealReadyAt = _livePlayStartTime + 14.0f + (float)Random.Shared.NextDouble() * 14.0f;
        _ctNextMeetTry = _livePlayStartTime + 8.0f + (float)Random.Shared.NextDouble() * 8.0f;

        if (_rolesReady)
            InitBotTimers(_livePlayStartTime);
    }

    public void OnRoundEnd()
    {
        _roundGen++;
        _freezeActive = true;
        _sleeperPath.Clear();
        _decoyPath.Clear();
        ReleaseAllBotUse();
        CancelCtTakeoverDefuse();
    }

    public void OnDisconnect(int slot)
    {
        _memories.Remove(slot);
        _holdingUseSlots.Remove(slot);
        _stuck.Remove(slot);
        _pendingBotKills.Remove(slot);
        _damagedCtSlots.Remove(slot);
        _lastPlayerNode.Remove(slot);
        _ctMeetArrivedTs.Remove(slot);
        if (_recipientMeetSlot == slot) { _recipientMeetSlot = -1; _recipientMeetPos = null; }
        if (_ctTakeoverDefuserSlot == slot) CancelCtTakeoverDefuse();
    }

    public void OnRolesAssigned(CCSPlayerController mole, CCSPlayerController decoy)
    {
        if (_isWarmup) return;
        _rolesReady = true;
        _rolesAssignedTime = Server.CurrentTime;

        if (mole != null && mole.IsBot)
        {
            var mp = GetPersonality(mole);
            _sleeperPlantDelay = 1.5f + mp.Caution * 2.0f;
        }

        if (!_freezeActive)
        {
            if (_livePlayStartTime <= 0f) _livePlayStartTime = Server.CurrentTime;
            InitBotTimers(_livePlayStartTime);
            _ctNextMeetTry = _livePlayStartTime + 8.0f + (float)Random.Shared.NextDouble() * 8.0f;
        }
    }

    private void InitBotTimers(float baseTime)
    {
        foreach (var bot in GetValidPlayers().Where(p => p.IsBot))
        {
            var mem = GetMemory(bot.Slot);
            mem.NextGloveCheckTime = baseTime + 10.0f + (float)Random.Shared.NextDouble() * 6.0f;
            mem.NextVoteCheckTime = baseTime + 22.0f + (float)Random.Shared.NextDouble() * 14.0f;
        }
    }

    public void OnMoleInfected(CCSPlayerController newMole)
    {
        _sleeperEliminated = false;
        _sleeperPath.Clear();
        _sleeperNextPathTime = 0f;
        if (newMole == null || !newMole.IsValid || !newMole.IsBot) return;
        _sleeperPlan = SleeperPlan.BlendUntilPlant;
        _sleeperPlantDelay = 1.5f + (float)Random.Shared.NextDouble() * 2.0f;
        _sleeperNextDefuseTry = _bombPlanted ? Server.CurrentTime + _sleeperPlantDelay : 0f;
        _sleeperScanInit = false;
    }

    public void OnSleeperDown()
    {
        _sleeperEliminated = true;
        _voteCycleId++;
    }

    public void OnSleeperVictory(CCSPlayerController mole)
    {
        _nextCombatTime = 0f;
        var aliveT = GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 2 && SleeperEngine.IsAlive(p) && (mole == null || p.Slot != mole.Slot)).ToList();
        if (aliveT.Count > 0 && mole != null)
        {
            var speaker = aliveT[Random.Shared.Next(aliveT.Count)];
            string msg = _engine.IsPredictedFinalOnCtWin()
                ? $"get {ShortName(mole.PlayerName)} they were the sleeper!"
                : "wait someone just defused our bomb?!";
            TrySayTeam(speaker, msg, isCommand: false, bypassCooldown: true);
        }
    }

    public void TickPostRoundSleeperWin(float delta, float now)
    {
        var mole = _engine.Mole;
        if (mole == null || !mole.IsValid || !SleeperEngine.IsAlive(mole)) return;

        var mp = SleeperEngine.GetPawn(mole);
        if (mp?.AbsOrigin == null) return;

        if (mole.IsBot)
            LockBotFire(mole, 20, skipC4: true);

        var players = GetValidPlayers();

        // CTs must not shoot the Sleeper once the defusal is done
        foreach (var ct in players.Where(p => p.IsBot && p.TeamNum == 3 && SleeperEngine.IsAlive(p)))
            LockBotFire(ct, 20);

        // Terrorists turn on the Sleeper and fire their actual weapon
        foreach (var bot in players.Where(p => p.IsBot && p.TeamNum == 2 && p.Slot != mole.Slot && SleeperEngine.IsAlive(p)))
        {
            var bp = SleeperEngine.GetPawn(bot);
            if (bp?.AbsOrigin == null) continue;

            float dist = Dist2D(bp.AbsOrigin, mp.AbsOrigin);
            float dz = MathF.Abs(bp.AbsOrigin.Z - mp.AbsOrigin.Z);

            if (dist > 130f && dist <= 340f && dz <= 55f)
                SteerToward(bot, bp, mp.AbsOrigin, 220f, now);

            if (dist > 700f || dz > 120f) continue;

            // Aim at the Sleeper's upper body
            var targetPos = new Vector(mp.AbsOrigin.X, mp.AbsOrigin.Y, mp.AbsOrigin.Z + 44f);
            var fromPos = new Vector(bp.AbsOrigin.X, bp.AbsOrigin.Y, bp.AbsOrigin.Z + 64f);
            float yaw = YawTo(fromPos, targetPos);
            float horizDist = MathF.Max(1f, Dist2D(fromPos, targetPos));
            float pitch = -MathF.Atan2(targetPos.Z - fromPos.Z, horizDist) * (180f / MathF.PI);

            try
            {
                bp.Teleport(null, new QAngle(pitch, yaw, 0f), null);
            }
            catch { }

            // Ensure the bot's weapon is allowed to fire immediately and press Attack
            var weapon = bp.WeaponServices?.ActiveWeapon?.Value;
            if (weapon != null && weapon.IsValid)
            {
                try
                {
                    if (weapon.NextPrimaryAttackTick > Server.TickCount)
                    {
                        weapon.NextPrimaryAttackTick = Server.TickCount;
                        SleeperEngine.MarkDirty(weapon, "CBasePlayerWeapon", "m_nNextPrimaryAttackTick");
                    }
                }
                catch { }
            }

            try
            {
                var mem = GetMemory(bot.Slot);
                if (now >= mem.NextAttackTime)
                {
                    mem.NextAttackTime = now + 0.12f;
                    bot.ExecuteClientCommand("+attack");
                    int botSlot = bot.Slot;
                    _host.AddTimer(0.08f, () =>
                    {
                        var b = FindPlayerBySlot(botSlot);
                        if (b != null && b.IsValid && b.IsBot)
                        {
                            try { b.ExecuteClientCommand("-attack"); } catch { }
                        }
                    });
                }
            }
            catch { }
        }
    }

    public void OnMarkedSuspectKilled(CCSPlayerController victim, bool wasSleeper)
    {
        var now = Server.CurrentTime;
        _voteCycleId++;
        _lastTVoteTime = now;
        _lastMarkedSuspectSlot = -1;

        if (!wasSleeper)
        {
            _innocentKillsCount++;
            _innocentKillPenalty += 25f;
            _nextVoteAfterKillAt = now + 22.0f + (float)Random.Shared.NextDouble() * 10.0f;

            var aliveT = GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 2 && SleeperEngine.IsAlive(p)).ToList();
            if (aliveT.Count > 0)
            {
                var speaker = aliveT[Random.Shared.Next(aliveT.Count)];
                var lines = new[] { "oops wrong guy my bad", "welp not sleeper chill on votes", "damn that wasnt them" };
                ScheduleTeamChat(speaker, 1.2f, 2.8f, lines[Random.Shared.Next(lines.Length)], isCommand: false,
                    stillValid: () => _engine.IsRoundLive && !_freezeActive);
            }
        }
        else
        {
            _nextVoteAfterKillAt = now + 999f;
        }
    }

    public void OnBombPlanted()
    {
        if (_bombPlanted) return;
        _bombPlanted = true;
        _bombPlantedTime = Server.CurrentTime;

        var now = Server.CurrentTime;
        _sleeperNextDefuseTry = now + _sleeperPlantDelay;
        _sleeperPath.Clear();
        _sleeperNextPathTime = 0f;
        _decoyNextTry = now + 5.0f + (float)Random.Shared.NextDouble() * 7.0f;
        _ctNextDroneTry = now + 5.5f + (float)Random.Shared.NextDouble() * 10.5f;
    }

    public void OnBombStolen(CCSPlayerController carrier, CCSPlayerController sleeper, Vector stealPos)
    {
        _bombStolenThisRound = true;
        _bombStolenFromSlot = carrier?.Slot ?? -1;
        _bombStolenBySlot = sleeper?.Slot ?? -1;
        _bombStolenTime = Server.CurrentTime;
        _sleeperCarriedBombSince = Server.CurrentTime;

        if (carrier != null && carrier.IsValid && carrier.IsBot)
        {
            var mem = GetMemory(carrier.Slot);
            if (!mem.HasPlannedStolenNotice)
            {
                mem.HasPlannedStolenNotice = true;
                var pers = GetPersonality(carrier);
                float noticeDelay = 9.0f + (1f - pers.Attention) * 2.5f;
                int gen = _roundGen;
                int carrierSlot = carrier.Slot;
                int suspectSlot = sleeper?.Slot ?? -1;

                _host.AddTimer(noticeDelay, () =>
                {
                    if (gen != _roundGen || !_engine.IsRoundLive || _freezeActive) return;
                    var c = FindPlayerBySlot(carrierSlot);
                    if (c == null || !SleeperEngine.IsAlive(c) || c.TeamNum != 2) return;

                    var lines = new[]
                    {
                        "wait where did the bomb go",
                        "yo someone stole c4 from me",
                        "huh bomb is gone someone took it"
                    };
                    TrySayTeam(c, lines[Random.Shared.Next(lines.Length)], isCommand: false, bypassCooldown: true);

                    if (suspectSlot >= 0 && suspectSlot != carrierSlot)
                        AddSuspicion(mem, suspectSlot, 25f + pers.Attention * 20f);
                });
            }
        }

        foreach (var t in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 2 && SleeperEngine.IsAlive(p)))
        {
            if (t.Slot == _bombStolenBySlot || t.Slot == _bombStolenFromSlot) continue;
            var tp = SleeperEngine.GetPawn(t);
            if (tp?.AbsOrigin == null || stealPos == null) continue;
            if (Dist2D(tp.AbsOrigin, stealPos) <= 360f && MathF.Abs(tp.AbsOrigin.Z - stealPos.Z) <= 70f && IsFacing(tp, stealPos, 0.55f))
            {
                var mem = GetMemory(t.Slot);
                var pers = GetPersonality(t);
                if (Random.Shared.NextDouble() < 0.25 + pers.Attention * 0.35)
                    AddSuspicion(mem, _bombStolenBySlot, 35f + pers.Attention * 20f);
            }
        }
    }

    public void OnDefuseStarted(CCSPlayerController who, bool isRealSleeper)
    {
        if (who == null || !who.IsValid || _freezeActive) return;
        var pawn = SleeperEngine.GetPawn(who);
        if (pawn?.AbsOrigin == null) return;

        var now = Server.CurrentTime;
        if (isRealSleeper) _moleDefuseStartedAt = now;
        var players = GetValidPlayers();

        foreach (var t in players.Where(p => p.IsBot && p.TeamNum == 2 && SleeperEngine.IsAlive(p)))
        {
            if (t.Slot == who.Slot) continue;
            var tp = SleeperEngine.GetPawn(t);
            if (tp?.AbsOrigin == null) continue;
            if (Dist2D(tp.AbsOrigin, pawn.AbsOrigin) <= 550f && MathF.Abs(tp.AbsOrigin.Z - pawn.AbsOrigin.Z) <= 75f && IsFacing(tp, pawn.AbsOrigin, 0.3f))
            {
                var mem = GetMemory(t.Slot);
                var pers = GetPersonality(t);
                AddSuspicion(mem, who.Slot, 55f + pers.Paranoia * 20f);
                mem.NextVoteCheckTime = Math.Min(mem.NextVoteCheckTime, now + 2.5f + (float)Random.Shared.NextDouble() * 3.0f);
            }
        }

        if (isRealSleeper)
            _nextTeamJamAllowedCheck = Math.Min(_nextTeamJamAllowedCheck, now + 1.8f + (float)Random.Shared.NextDouble() * 2.5f);

        foreach (var ct in players.Where(p => p.IsBot && p.TeamNum == 3 && SleeperEngine.IsAlive(p)))
        {
            var ctp = SleeperEngine.GetPawn(ct);
            if (ctp?.AbsOrigin == null) continue;
            if (Dist2D(ctp.AbsOrigin, pawn.AbsOrigin) > 600f || MathF.Abs(ctp.AbsOrigin.Z - pawn.AbsOrigin.Z) > 75f) continue;
            if (!IsFacing(ctp, pawn.AbsOrigin, 0.35f)) continue;

            var mem = GetMemory(ct.Slot);
            if (mem.ClearedPlainSlots.Contains(who.Slot) || mem.BelievedSleeperSlot >= 0) continue;
            if (!_damagedCtSlots.Contains(who.Slot))
                mem.BelievedSleeperSlot = who.Slot;
        }
    }

    public void OnDecoyDefuseFailed(CCSPlayerController decoy, Vector bombPos)
    {
        if (decoy == null || !decoy.IsValid) return;
        _holdingUseSlots.Remove(decoy.Slot);

        if (decoy.IsBot)
        {
            _decoyCurrentlyHolding = false;
            _decoyAttemptsUsed++;
            _decoyRetreatUntil = Server.CurrentTime + 5.0f + (float)Random.Shared.NextDouble() * 5.0f;
            _decoyRetreatFrom = bombPos;
            _decoyNextTry = _decoyRetreatUntil + 2.5f + (float)Random.Shared.NextDouble() * 4.5f;
        }

        bool announced = false;
        foreach (var t in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 2 && SleeperEngine.IsAlive(p)))
        {
            if (t.Slot == decoy.Slot) continue;
            var tp = SleeperEngine.GetPawn(t);
            if (tp?.AbsOrigin == null || bombPos == null) continue;
            if (Dist2D(tp.AbsOrigin, bombPos) > 600f || MathF.Abs(tp.AbsOrigin.Z - bombPos.Z) > 75f) continue;

            var mem = GetMemory(t.Slot);
            mem.ClearedDecoys.Add(decoy.Slot);
            mem.Suspicion[decoy.Slot] = -100f;

            var pers = GetPersonality(t);
            if (!announced && Random.Shared.NextDouble() < pers.Chattiness)
            {
                announced = true;
                var name = ShortName(decoy.PlayerName);
                int decoySlot = decoy.Slot;
                ScheduleTeamChat(t, 1.0f, 2.4f, $"nah {name} failed defuse they decoy", isCommand: false,
                    stillValid: () => _engine.IsRoundLive && !_freezeActive && FindPlayerBySlot(decoySlot) != null);
            }
        }
    }

    public void OnDroneUsed(CCSPlayerController user, bool jammed, IReadOnlyList<string> places, int deceasedCount, bool allDead)
    {
        _lastDroneReadoutForT = Server.CurrentTime;
        if (jammed) return;

        BroadcastDroneIntelToCtBots(user, places, deceasedCount, allDead, announceInChat: false);
        _nextTeamJamAllowedCheck = Math.Min(_nextTeamJamAllowedCheck, Server.CurrentTime + 2.0f + (float)Random.Shared.NextDouble() * 3.5f);
    }

    public void OnMeetCommandUsed(CCSPlayerController sender, bool jammed, string location, CCSPlayerController recipient, bool toDecoy, Vector meetPos)
    {
        if (jammed) return;

        var now = Server.CurrentTime;
        _ctMeetSentThisRound = true;
        _activeMeetLocation = location;
        _activeMeetUntil = now + 35f;
        _ctMeetArrivedTs.Clear();

        // The location arrives pre-resolved by the engine. Only fall back to the sender position if it is missing.
        if (meetPos != null)
            _activeMeetPos = new Vector(meetPos.X, meetPos.Y, meetPos.Z);
        else if (sender != null && sender.IsValid && SleeperEngine.GetPawn(sender)?.AbsOrigin is Vector sp)
            _activeMeetPos = new Vector(sp.X, sp.Y, sp.Z);
        else
            _activeMeetPos = null;

        // CT bots do NOT move to the spot. Only the recipient bot pathfinds there.
        if (recipient != null && recipient.IsValid && recipient.IsBot && SleeperEngine.IsAlive(recipient) && _activeMeetPos != null)
        {
            _recipientMeetSlot = recipient.Slot;
            _recipientMeetPos = new Vector(_activeMeetPos.X, _activeMeetPos.Y, _activeMeetPos.Z);
            _recipientMeetUntil = now + 35f;
            _recipientMeetArrivedAt = -1f;
            _sleeperPath.Clear();
            _sleeperNextPathTime = 0f;
            _decoyPath.Clear();
            _decoyNextPathTime = 0f;
        }
    }

    public void OnHumanSuspectVote(CCSPlayerController voter, CCSPlayerController target)
    {
        var now = Server.CurrentTime;
        foreach (var t in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 2 && SleeperEngine.IsAlive(p)))
        {
            var mem = GetMemory(t.Slot);
            float candidateTime = now + 4.5f + (float)Random.Shared.NextDouble() * 6.0f;
            if (mem.NextVoteCheckTime > candidateTime)
                mem.NextVoteCheckTime = candidateTime;
        }
    }

    public void OnPlayerDeath(CCSPlayerController victim, CCSPlayerController killer)
    {
        if (victim == null) return;
        _holdingUseSlots.Remove(victim.Slot);
        _ctMeetArrivedTs.Remove(victim.Slot);
        if (_recipientMeetSlot == victim.Slot) { _recipientMeetSlot = -1; _recipientMeetPos = null; }
        if (_ctTakeoverDefuserSlot == victim.Slot) CancelCtTakeoverDefuse();

        foreach (var ct in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 3 && SleeperEngine.IsAlive(p)))
        {
            var mem = GetMemory(ct.Slot);
            if (mem.BelievedSleeperSlot == victim.Slot)
            {
                mem.BelievedSleeperSlot = -1;
                if (_engine.Mole == null || !SleeperEngine.IsAlive(_engine.Mole))
                    mem.SleeperKnownDead = true;
            }
        }
    }

    public bool TryConsumePendingBotKill(int victimSlot, out CCSPlayerController killer)
    {
        killer = null;
        if (!_pendingBotKills.TryGetValue(victimSlot, out var entry)) return false;
        _pendingBotKills.Remove(victimSlot);
        if (Server.CurrentTime - entry.time > 1.5f) return false;
        killer = FindPlayerBySlot(entry.killerSlot);
        return killer != null && killer.IsValid;
    }

    public bool OnPlayerHurtCheckProtection(CCSPlayerController attacker, CCSPlayerController victim, int dmgHealth, int dmgArmor)
    {
        var mole = _engine.Mole;

        if (attacker.TeamNum == 2 && victim.TeamNum == 3)
        {
            _damagedCtSlots.Add(attacker.Slot);

            var vp = SleeperEngine.GetPawn(victim);
            if (vp?.AbsOrigin != null)
            {
                foreach (var t in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 2 && SleeperEngine.IsAlive(p)))
                {
                    if (t.Slot == attacker.Slot) continue;
                    var tp = SleeperEngine.GetPawn(t);
                    if (tp?.AbsOrigin != null && Dist2D(tp.AbsOrigin, vp.AbsOrigin) <= 680f && MathF.Abs(tp.AbsOrigin.Z - vp.AbsOrigin.Z) <= 80f)
                        AddSuspicion(GetMemory(t.Slot), attacker.Slot, -12f);
                }
            }

            // Sleeper bot must never harm CTs under any circumstance
            if (attacker.IsBot && mole != null && attacker.Slot == mole.Slot)
            {
                RefundDamage(victim, dmgHealth, dmgArmor);
                LockBotFire(attacker, 40, skipC4: true);
                return true;
            }
        }

        if (victim.IsBot && victim.Slot == _ctTakeoverDefuserSlot && _ctTakeoverBarActive)
        {
            var bomb = FindPlantedBomb();
            float timeLeft = GetBombTimeLeft(bomb);
            float needed = HasDefuserKit(victim) ? 6.5f : 11.5f;
            if (timeLeft > needed)
            {
                CancelCtTakeoverDefuse();
                _ctTakeoverBreakOffUntil = Server.CurrentTime + 2.5f + (float)Random.Shared.NextDouble() * 2.0f;
            }
        }

        if (attacker.IsBot && attacker.TeamNum == 3 && victim.TeamNum == 2)
        {
            if (ShouldCtBotProtect(attacker, victim))
            {
                RefundDamage(victim, dmgHealth, dmgArmor);
                LockBotFire(attacker, 45);
                return true;
            }
        }

        return false;
    }

    public bool IsHoldingUse(int slot) => _holdingUseSlots.Contains(slot);

    // ---------- main tick ----------

    public void OnTick(float delta, CBaseEntity plantedBombEntity)
    {
        if (!_engine.IsRoundLive || _isWarmup || _freezeActive) return;

        var now = Server.CurrentTime;
        var plantedBomb = plantedBombEntity as CPlantedC4 ?? FindPlantedBomb();

        if (plantedBomb != null && !_bombPlanted)
            OnBombPlanted();

        var players = GetValidPlayers();

        if (now >= _nextNavSampleTime)
        {
            _nextNavSampleTime = now + 0.35f;
            UpdateNavGraph(players);
        }

        if (now >= _nextCacheTime)
        {
            _nextCacheTime = now + 0.25f;
            UpdateBombCarrierCache(players);
            if (_bombSites.Count == 0) CacheBombSites();
        }

        var marked = _engine.MarkedSuspect;
        int markedSlot = marked != null && marked.IsValid ? marked.Slot : -1;
        if (markedSlot != _lastMarkedSuspectSlot)
        {
            _lastMarkedSuspectSlot = markedSlot;
            if (markedSlot >= 0)
                _markedSuspectFireReadyAt = now + 1.8f + (float)Random.Shared.NextDouble() * 1.6f;
        }

        TickFireSuppression(players);

        if (_rolesReady)
        {
            var mole = _engine.Mole;
            var decoy = _engine.Decoy;

            if (mole != null && mole.IsValid && mole.IsBot && SleeperEngine.IsAlive(mole) && mole.TeamNum == 2)
                TickSleeperBot(mole, plantedBomb, players, now);

            if (decoy != null && decoy.IsValid && decoy.IsBot && SleeperEngine.IsAlive(decoy) && decoy.TeamNum == 2)
                TickDecoyBot(decoy, plantedBomb, players, now);

            TickTerroristBots(players, mole, decoy, plantedBomb, now);
            TickCtBots(players, mole, decoy, plantedBomb, delta, now);
        }

        if (now >= _nextCombatTime)
        {
            _nextCombatTime = now + 0.16f;
            TickMarkedSuspectCombat(players, now);
        }
    }

    // ---------- Sleeper bot ----------

    private void TickSleeperBot(CCSPlayerController bot, CPlantedC4 bomb, List<CCSPlayerController> players, float now)
    {
        var pawn = SleeperEngine.GetPawn(bot);
        if (pawn?.AbsOrigin == null) return;

        // Already actively defusing — stay locked on bomb and sweep watch toward Ts
        if (_engine.IsMoleDefusing && bomb != null && _holdingUseSlots.Contains(bot.Slot))
        {
            ScanEntrancesWhileDefusing(bot, pawn, bomb.AbsOrigin!, players, now);
            return;
        }

        if (!_bombPlanted || bomb?.AbsOrigin == null)
        {
            _holdingUseSlots.Remove(bot.Slot);

            // Respond to a CT !meet call before the carrier branch so a bomb carrier still walks to the spot
            if (_recipientMeetSlot == bot.Slot && _recipientMeetPos != null && now < _recipientMeetUntil)
            {
                float dMeet = Dist2D(pawn.AbsOrigin, _recipientMeetPos);
                if (dMeet > 130f)
                {
                    SteerSmartToward(bot, pawn, _recipientMeetPos, 220f, now, _sleeperPath, ref _sleeperNextPathTime);
                    return;
                }

                if (_cachedCarrierSlot != bot.Slot)
                {
                    if (_recipientMeetArrivedAt < 0f) _recipientMeetArrivedAt = now;
                    float sweep = MathF.Sin(now * 1.3f) * 45f;
                    ZeroHorizontalVelocity(pawn, NormalizeYaw(GetYaw(pawn) + sweep * 0.08f));
                    if (now - _recipientMeetArrivedAt >= 6.5f)
                    {
                        _recipientMeetPos = null;
                        _recipientMeetSlot = -1;
                    }
                    return;
                }
                // Carrying the bomb and already on the callout: fall through so native plant AI can work
            }

            // If Sleeper already has the bomb, let CS2's native navmesh AI walk them to a bombsite & plant
            if (_cachedCarrierSlot == bot.Slot)
            {
                if (_sleeperCarriedBombSince < 0f) _sleeperCarriedBombSince = now;
                return;
            }

            // Randomized StealAndPlant plan
            if (_sleeperPlan == SleeperPlan.StealAndPlant && _cachedCarrierSlot >= 0 && _cachedCarrierSlot != bot.Slot && now >= _sleeperStealReadyAt)
            {
                var carrier = players.FirstOrDefault(p => p.Slot == _cachedCarrierSlot && SleeperEngine.IsAlive(p));
                var cp = carrier != null ? SleeperEngine.GetPawn(carrier) : null;
                if (carrier != null && cp?.AbsOrigin != null && CarrierHasLeftSpawn(cp.AbsOrigin, now))
                {
                    float dist = Dist2D(pawn.AbsOrigin, cp.AbsOrigin);
                    float dz = MathF.Abs(pawn.AbsOrigin.Z - cp.AbsOrigin.Z);
                    if (dist <= 95f && dz <= 60f)
                    {
                        if (_sleeperStealHoverSince < 0f) _sleeperStealHoverSince = now;
                        if (now - _sleeperStealHoverSince >= 1.5f)
                        {
                            if (_engine.StealBombFromCarrier(carrier, bot))
                            {
                                _cachedCarrierSlot = bot.Slot;
                                _sleeperStealHoverSince = -1f;
                            }
                        }
                    }
                    else
                    {
                        _sleeperStealHoverSince = -1f;
                        if (dist > 75f && dist <= 550f && dz <= 80f)
                            SteerSmartToward(bot, pawn, cp.AbsOrigin, 215f, now, _sleeperPath, ref _sleeperNextPathTime);
                    }
                    return;
                }
            }

            // Let CS2's native bot AI handle movement/aim smoothly; TickFireSuppression prevents attacking CTs
            return;
        }

        // Bomb IS planted: match SleeperEngine's 3D radius check so the bot always walks fully inside range
        var bombPos = bomb.AbsOrigin;
        float dist3D = Dist3D(pawn.AbsOrigin, bombPos);
        float enterRadius = MathF.Max(45f, _cfg.Radius - 10f);
        float timeLeft = GetBombTimeLeft(bomb);

        if (dist3D <= enterRadius)
        {
            bool urgent = timeLeft <= (_cfg.DefuseTime + 12.0f);
            if (now >= _sleeperNextDefuseTry || urgent)
            {
                _sleeperScanInit = false;
                _holdingUseSlots.Add(bot.Slot);
                ScanEntrancesWhileDefusing(bot, pawn, bombPos, players, now);
            }
            else
            {
                _holdingUseSlots.Remove(bot.Slot);
                ZeroHorizontalVelocity(pawn, YawTo(pawn.AbsOrigin, bombPos));
            }
        }
        else
        {
            _holdingUseSlots.Remove(bot.Slot);
            SteerSmartToward(bot, pawn, bombPos, 225f, now, _sleeperPath, ref _sleeperNextPathTime);
        }
    }

    private void ScanEntrancesWhileDefusing(CCSPlayerController bot, CCSPlayerPawn pawn, Vector bombPos, List<CCSPlayerController> players, float now)
    {
        if (!_sleeperScanInit)
        {
            _sleeperScanInit = true;
            // Watch toward the nearest Terrorist (not CTs)
            var watchTarget = players
                .Where(p => p.TeamNum == 2 && p.Slot != bot.Slot && SleeperEngine.IsAlive(p))
                .Select(p => SleeperEngine.GetPawn(p)?.AbsOrigin)
                .Where(o => o != null)
                .OrderBy(o => Dist2D(pawn.AbsOrigin!, o!))
                .FirstOrDefault();

            _sleeperScanYawBase = watchTarget != null ? YawTo(pawn.AbsOrigin!, watchTarget) : YawTo(pawn.AbsOrigin!, bombPos);
        }

        float sweep = MathF.Sin(now * 1.4f) * 48f;
        ZeroHorizontalVelocity(pawn, NormalizeYaw(_sleeperScanYawBase + sweep));
    }

    // ---------- Decoy bot ----------

    private void TickDecoyBot(CCSPlayerController bot, CPlantedC4 bomb, List<CCSPlayerController> players, float now)
    {
        var pawn = SleeperEngine.GetPawn(bot);
        if (pawn?.AbsOrigin == null) return;

        if (_engine.MarkedSuspect != null && _engine.MarkedSuspect.Slot == bot.Slot)
        {
            _holdingUseSlots.Remove(bot.Slot);
            _decoyCurrentlyHolding = false;
            var closestT = players
                .Where(p => p.TeamNum == 2 && p.Slot != bot.Slot && SleeperEngine.IsAlive(p))
                .Select(p => SleeperEngine.GetPawn(p)?.AbsOrigin)
                .Where(o => o != null)
                .OrderBy(o => Dist2D(pawn.AbsOrigin, o!))
                .FirstOrDefault();
            if (closestT != null && Dist2D(pawn.AbsOrigin, closestT) < 350f)
                SteerAwayFrom(bot, pawn, closestT, 220f, now);
            return;
        }

        if (now < _decoyRetreatUntil && _decoyRetreatFrom != null)
        {
            _holdingUseSlots.Remove(bot.Slot);
            _decoyCurrentlyHolding = false;
            if (Dist2D(pawn.AbsOrigin, _decoyRetreatFrom) < _cfg.Radius + 100f)
                SteerAwayFrom(bot, pawn, _decoyRetreatFrom, 210f, now);
            return;
        }

        // If Decoy accidentally received the 20% misrouted !meet message, act on it before plant
        if (!_bombPlanted && _recipientMeetSlot == bot.Slot && _recipientMeetPos != null && now < _recipientMeetUntil)
        {
            _holdingUseSlots.Remove(bot.Slot);
            _decoyCurrentlyHolding = false;
            float dMeet = Dist2D(pawn.AbsOrigin, _recipientMeetPos);
            if (dMeet > 130f)
            {
                SteerSmartToward(bot, pawn, _recipientMeetPos, 220f, now, _decoyPath, ref _decoyNextPathTime);
            }
            else
            {
                if (_recipientMeetArrivedAt < 0f) _recipientMeetArrivedAt = now;
                float sweep = MathF.Sin(now * 1.3f) * 45f;
                ZeroHorizontalVelocity(pawn, NormalizeYaw(GetYaw(pawn) + sweep * 0.08f));
                if (now - _recipientMeetArrivedAt >= 6.5f)
                {
                    _recipientMeetPos = null;
                    _recipientMeetSlot = -1;
                }
            }
            return;
        }

        if (!_bombPlanted || bomb == null || _decoyAttemptsUsed >= _decoyMaxAttempts || _engine.IsDecoyLocked)
        {
            _holdingUseSlots.Remove(bot.Slot);
            _decoyCurrentlyHolding = false;
            return;
        }

        if (now < _decoyNextTry)
        {
            _holdingUseSlots.Remove(bot.Slot);
            return;
        }

        var pers = GetPersonality(bot);
        bool watchedByT = players.Any(p =>
            p.TeamNum == 2 && p.Slot != bot.Slot && SleeperEngine.IsAlive(p) &&
            SleeperEngine.GetPawn(p) is CCSPlayerPawn tp &&
            tp.AbsOrigin != null &&
            Dist2D(tp.AbsOrigin, pawn.AbsOrigin) <= (320f + pers.Caution * 160f) &&
            MathF.Abs(tp.AbsOrigin.Z - pawn.AbsOrigin.Z) <= 70f &&
            IsFacing(tp, pawn.AbsOrigin, 0.65f));

        if (watchedByT && pers.Caution > 0.35f)
        {
            _holdingUseSlots.Remove(bot.Slot);
            if (_decoyCurrentlyHolding && now - _decoyHoldStartedAt >= 1.2f)
            {
                _decoyAttemptsUsed++;
                _decoyCurrentlyHolding = false;
            }
            _decoyRetreatUntil = now + 3.0f + (float)Random.Shared.NextDouble() * 3.5f;
            _decoyRetreatFrom = bomb.AbsOrigin!;
            return;
        }

        float distToBomb = Dist2D(pawn.AbsOrigin, bomb.AbsOrigin!);
        float dzBomb = MathF.Abs(pawn.AbsOrigin.Z - bomb.AbsOrigin!.Z);
        if (distToBomb <= MathF.Max(45f, _cfg.Radius - 12f) && dzBomb <= 65f)
        {
            if (!_decoyCurrentlyHolding)
            {
                _decoyCurrentlyHolding = true;
                _decoyHoldStartedAt = now;
                _decoyAttemptIsFull = Random.Shared.NextDouble() < 0.55;
                float holdDur = _decoyAttemptIsFull
                    ? _cfg.DecoyCap + 0.5f
                    : Math.Clamp(1.2f + (float)Random.Shared.NextDouble() * Math.Max(0.8f, _cfg.DecoyCap - 2.0f), 1.2f, _cfg.DecoyCap - 0.6f);
                _decoyCurrentHoldEnd = now + holdDur;
            }

            if (now >= _decoyCurrentHoldEnd && !_decoyAttemptIsFull)
            {
                _holdingUseSlots.Remove(bot.Slot);
                _decoyCurrentlyHolding = false;
                _decoyAttemptsUsed++;
                _decoyRetreatUntil = now + 4.0f + (float)Random.Shared.NextDouble() * 4.5f;
                _decoyRetreatFrom = bomb.AbsOrigin!;
                _decoyNextTry = _decoyRetreatUntil + 2.0f + (float)Random.Shared.NextDouble() * 3.5f;
                return;
            }

            _holdingUseSlots.Add(bot.Slot);
            ZeroHorizontalVelocity(pawn, YawTo(pawn.AbsOrigin, bomb.AbsOrigin!));
        }
        else
        {
            _holdingUseSlots.Remove(bot.Slot);
            _decoyCurrentlyHolding = false;
            if (distToBomb <= 210f && dzBomb <= 55f)
                SteerToward(bot, pawn, bomb.AbsOrigin!, 210f, now);
        }
    }

    // ---------- Terrorist bots ----------

    private void TickTerroristBots(List<CCSPlayerController> players, CCSPlayerController mole, CCSPlayerController decoy, CPlantedC4 bomb, float now)
    {
        var aliveTs = players.Where(p => p.TeamNum == 2 && SleeperEngine.IsAlive(p)).ToList();
        var marked = _engine.MarkedSuspect;
        float liveElapsed = now - _livePlayStartTime;

        if (now >= _carrierHoverCheckTime)
        {
            _carrierHoverCheckTime = now + 0.25f;

            bool canTrackHover = !_bombPlanted && _cachedCarrierSlot >= 0 && liveElapsed >= 14.0f;
            var carrier = canTrackHover ? aliveTs.FirstOrDefault(p => p.Slot == _cachedCarrierSlot) : null;
            var cp = carrier != null ? SleeperEngine.GetPawn(carrier) : null;
            bool carrierReady = cp?.AbsOrigin != null && CarrierHasLeftSpawn(cp.AbsOrigin, now);

            foreach (var obs in aliveTs.Where(p => p.IsBot))
            {
                var om = GetMemory(obs.Slot);
                var op = SleeperEngine.GetPawn(obs);
                var activelySeenThisTick = new HashSet<int>();

                if (carrierReady && op?.AbsOrigin != null)
                {
                    foreach (var t in aliveTs.Where(p => p.Slot != _cachedCarrierSlot && p.Slot != obs.Slot))
                    {
                        var tp = SleeperEngine.GetPawn(t);
                        if (tp?.AbsOrigin == null) continue;

                        float dCarrier = Dist2D(tp.AbsOrigin, cp!.AbsOrigin!);
                        float dzCarrier = MathF.Abs(tp.AbsOrigin.Z - cp.AbsOrigin.Z);
                        float dObs = Dist2D(op.AbsOrigin, tp.AbsOrigin);
                        float dzObs = MathF.Abs(op.AbsOrigin.Z - tp.AbsOrigin.Z);

                        if (dCarrier <= 115f && dzCarrier <= 55f && dObs <= 420f && dzObs <= 70f && IsFacing(op, tp.AbsOrigin, 0.55f))
                        {
                            activelySeenThisTick.Add(t.Slot);
                            om.CarrierHoverTime.TryGetValue(t.Slot, out float ht);
                            ht += 0.25f;
                            om.CarrierHoverTime[t.Slot] = ht;
                            _lastActiveHoverAt[(obs.Slot, t.Slot)] = now;

                            if (ht >= 5.0f && !om.ClearedDecoys.Contains(t.Slot))
                            {
                                om.CarrierHoverTime[t.Slot] = 1.5f;
                                var opers = GetPersonality(obs);
                                AddSuspicion(om, t.Slot, 24f + opers.Paranoia * 14f);

                                if (!_tHoverCalloutSlots.Contains(t.Slot) && Random.Shared.NextDouble() < opers.Chattiness * 0.65f)
                                {
                                    int targetSlot = t.Slot;
                                    int carrierSlot = _cachedCarrierSlot;
                                    _tHoverCalloutSlots.Add(t.Slot);
                                    ScheduleTeamChat(obs, 0.5f, 1.4f, $"why is {ShortName(t.PlayerName)} hovering the bomb",
                                        isCommand: false,
                                        stillValid: () => IsStillActivelyHovering(targetSlot, carrierSlot));
                                }
                            }
                        }
                    }
                }

                foreach (var key in om.CarrierHoverTime.Keys.ToList())
                {
                    if (!activelySeenThisTick.Contains(key))
                    {
                        float nextVal = om.CarrierHoverTime[key] - 0.35f;
                        if (nextVal <= 0f) om.CarrierHoverTime.Remove(key);
                        else om.CarrierHoverTime[key] = nextVal;
                    }
                }
            }
        }

        if (liveElapsed >= 10.0f && now >= _nextTeamJamAllowedCheck && now >= _engine.JamCooldownUntil && now >= _engine.JamUntil)
        {
            _nextTeamJamAllowedCheck = now + 4.0f + (float)Random.Shared.NextDouble() * 4.0f;
            TryTerroristBotJam(aliveTs, mole, bomb, players, now, liveElapsed);
        }

        foreach (var bot in aliveTs.Where(p => p.IsBot))
        {
            bool isSleeper = mole != null && bot.Slot == mole.Slot;
            var mem = GetMemory(bot.Slot);
            var pers = GetPersonality(bot);
            var pawn = SleeperEngine.GetPawn(bot);
            if (pawn?.AbsOrigin == null) continue;

            if (marked != null && marked.Slot != bot.Slot && SleeperEngine.IsAlive(marked) && !isSleeper)
            {
                var mp = SleeperEngine.GetPawn(marked);
                if (mp?.AbsOrigin != null)
                {
                    float distToSuspect = Dist2D(pawn.AbsOrigin, mp.AbsOrigin);
                    float dzSuspect = MathF.Abs(pawn.AbsOrigin.Z - mp.AbsOrigin.Z);
                    if (distToSuspect > 130f && distToSuspect <= 340f && dzSuspect <= 55f)
                        SteerToward(bot, pawn, mp.AbsOrigin, 210f, now);
                }
            }

            // Continuously suspect Sleeper or Decoy if seen actively defusing
            CCSPlayerController activeDefuser =
                _engine.IsMoleDefusing ? mole :
                _engine.IsDecoyBarActive ? decoy : null;

            if (!isSleeper && activeDefuser != null && activeDefuser.IsValid && activeDefuser.Slot != bot.Slot && SleeperEngine.IsAlive(activeDefuser))
            {
                var dp = SleeperEngine.GetPawn(activeDefuser);
                if (dp?.AbsOrigin != null &&
                    Dist2D(pawn.AbsOrigin, dp.AbsOrigin) <= 550f &&
                    MathF.Abs(pawn.AbsOrigin.Z - dp.AbsOrigin.Z) <= 75f &&
                    IsFacing(pawn, dp.AbsOrigin, 0.3f))
                {
                    AddSuspicion(mem, activeDefuser.Slot, 60f);
                    mem.NextVoteCheckTime = Math.Min(mem.NextVoteCheckTime, now + 1.2f);
                }
            }

            if (!isSleeper && liveElapsed >= 10.0f && now >= mem.NextGloveCheckTime)
            {
                mem.NextGloveCheckTime = now + 2.5f + (float)Random.Shared.NextDouble() * 1.2f;

                if (mole != null && mole.Slot != bot.Slot && SleeperEngine.IsAlive(mole))
                {
                    var mp = SleeperEngine.GetPawn(mole);
                    if (mp?.AbsOrigin != null &&
                        Dist2D(pawn.AbsOrigin, mp.AbsOrigin) <= 185f &&
                        MathF.Abs(pawn.AbsOrigin.Z - mp.AbsOrigin.Z) <= 60f &&
                        IsFacing(pawn, mp.AbsOrigin, 0.72f))
                    {
                        double spotChance = 0.06 + pers.Attention * 0.09;
                        if (Random.Shared.NextDouble() < spotChance)
                        {
                            if (!mem.SpottedGlovesOnce)
                            {
                                mem.SpottedGlovesOnce = true;
                                AddSuspicion(mem, mole.Slot, 45f);
                            }
                            else if (!mem.ConfirmedGloves)
                            {
                                mem.ConfirmedGloves = true;
                                AddSuspicion(mem, mole.Slot, 45f);
                            }

                            if (mem.ConfirmedGloves && !_tGloveCalloutDone && Random.Shared.NextDouble() < pers.Chattiness)
                            {
                                _tGloveCalloutDone = true;
                                int moleSlot = mole.Slot;
                                int obsSlot = bot.Slot;
                                ScheduleTeamChat(bot, 0.7f, 1.8f, $"yo {ShortName(mole.PlayerName)} has red gloves",
                                    isCommand: false,
                                    stillValid: () =>
                                    {
                                        var m = FindPlayerBySlot(moleSlot);
                                        var o = FindPlayerBySlot(obsSlot);
                                        if (m == null || o == null || !SleeperEngine.IsAlive(m) || !SleeperEngine.IsAlive(o)) return false;
                                        var mo = SleeperEngine.GetPawn(m)?.AbsOrigin;
                                        var oo = SleeperEngine.GetPawn(o)?.AbsOrigin;
                                        return mo != null && oo != null && Dist2D(oo, mo) <= 450f;
                                    });
                            }
                        }
                    }
                }
            }

            if (!_sleeperEliminated && aliveTs.Count >= 2 && now >= mem.NextVoteCheckTime)
            {
                mem.NextVoteCheckTime = now + 7.5f + (float)Random.Shared.NextDouble() * 8.0f;
                TryTerroristBotVote(bot, mem, pers, aliveTs, mole, decoy, isSleeper, now, liveElapsed);
            }
        }
    }

    private bool IsStillActivelyHovering(int targetSlot, int carrierSlot)
    {
        if (!_engine.IsRoundLive || _freezeActive || _bombPlanted) return false;
        var target = FindPlayerBySlot(targetSlot);
        var carrier = FindPlayerBySlot(carrierSlot);
        if (target == null || carrier == null || !SleeperEngine.IsAlive(target) || !SleeperEngine.IsAlive(carrier)) return false;
        var tp = SleeperEngine.GetPawn(target)?.AbsOrigin;
        var cp = SleeperEngine.GetPawn(carrier)?.AbsOrigin;
        return tp != null && cp != null && Dist2D(tp, cp) <= 135f;
    }

    private void TryTerroristBotJam(List<CCSPlayerController> aliveTs, CCSPlayerController mole, CPlantedC4 bomb, List<CCSPlayerController> players, float now, float liveElapsed)
    {
        var eligible = aliveTs.Where(p => p.IsBot && (mole == null || p.Slot != mole.Slot)).ToList();
        if (eligible.Count == 0) return;

        bool earlyWindow = liveElapsed >= 12.0f && liveElapsed <= 30.0f;
        bool freshDrone = _lastDroneReadoutForT > 0f && now - _lastDroneReadoutForT >= 1.5f && now - _lastDroneReadoutForT <= 7.0f;
        bool sleeperDefusing = _engine.IsMoleDefusing && _moleDefuseStartedAt > 0f && now - _moleDefuseStartedAt >= 2.0f;
        bool ctPressingSite = bomb?.AbsOrigin != null && players.Any(p =>
            p.TeamNum == 3 && SleeperEngine.IsAlive(p) &&
            SleeperEngine.GetPawn(p)?.AbsOrigin is Vector cp &&
            Dist2D(cp, bomb.AbsOrigin) <= 500f);

        bool shouldJam = freshDrone || sleeperDefusing || ctPressingSite || (earlyWindow && Random.Shared.NextDouble() < 0.25);
        if (!shouldJam) return;

        var bot = eligible[Random.Shared.Next(eligible.Count)];
        if (!CanBotSpeakOnTeam(2, isCommand: true)) return;

        string msg = freshDrone ? "jamming before they drone" :
                     ctPressingSite ? "cts close to site jamming" :
                     "!jam";

        SayTeamThenAction(bot, msg, 0.7f, 1.5f, isCommand: true, () =>
        {
            if (!_engine.IsRoundLive || _freezeActive || !SleeperEngine.IsAlive(bot) || bot.TeamNum != 2) return;
            if (_engine.CurrentTime < _engine.JamCooldownUntil) return;
            _engine.BotExecuteJam(bot);
        });
    }

    private void TryTerroristBotVote(
        CCSPlayerController bot,
        BotMemory mem,
        BotPersonality pers,
        List<CCSPlayerController> aliveTs,
        CCSPlayerController mole,
        CCSPlayerController decoy,
        bool isSleeper,
        float now,
        float liveElapsed)
    {
        if (now < _nextTeamVoteAllowedAt || now < _nextVoteAfterKillAt) return;
        if (mem.LastVotedCycleId == _voteCycleId) return;

        var existingVotes = _engine.SuspectVotes
            .Where(kv => aliveTs.Any(t => t.Slot == kv.Key) && aliveTs.Any(t => t.Slot == kv.Value))
            .ToList();
        bool existingVoteExists = existingVotes.Count > 0;

        float threshold = 65f + (1f - pers.Paranoia) * 30f + _innocentKillPenalty;
        float topSusp = mem.Suspicion
            .Where(kv => kv.Key != bot.Slot && !mem.ClearedDecoys.Contains(kv.Key) && aliveTs.Any(t => t.Slot == kv.Key))
            .Select(kv => kv.Value)
            .DefaultIfEmpty(0f)
            .Max();

        if (existingVoteExists && (now - _lastTVoteTime) < 4.0f) return;

        bool caughtDefusing = _bombPlanted && (
            topSusp >= 55f ||
            (_engine.IsMoleDefusing && mole != null && mole.Slot != bot.Slot) ||
            (_engine.IsDecoyBarActive && decoy != null && decoy.Slot != bot.Slot));

        if (!existingVoteExists)
        {
            if (liveElapsed < 22.0f && !caughtDefusing) return;
            if (aliveTs.Count < 3 && !caughtDefusing) return;
            if (_innocentKillsCount >= 2 && !caughtDefusing) return;
            if (topSusp < threshold) return;
        }
        else if (isSleeper)
        {
            if (Random.Shared.NextDouble() > 0.65) return;
        }

        CCSPlayerController target = PickTerroristVoteTarget(bot, mem, aliveTs, mole, decoy, existingVoteExists);
        if (target == null || target.Slot == bot.Slot) return;

        if (!CanBotSpeakOnTeam(2, isCommand: true)) return;

        mem.LastVotedCycleId = _voteCycleId;
        mem.LastVotedSlot = target.Slot;
        _lastTVoteTime = now;
        _nextTeamVoteAllowedAt = now + 5.5f + (float)Random.Shared.NextDouble() * 4.5f;

        string query = GetUniqueNameQuery(target, aliveTs);
        string chatLine = Random.Shared.Next(3) switch
        {
            0 => $"!sus {query.ToLowerInvariant()}",
            1 => $"voting {query.ToLowerInvariant()}",
            _ => $"!sus {query.ToLowerInvariant()} kinda sketchy"
        };

        SayTeamThenAction(bot, chatLine, 0.7f, 1.5f, isCommand: true, () =>
        {
            if (!_engine.IsRoundLive || _freezeActive || _sleeperEliminated || !SleeperEngine.IsAlive(bot) || bot.TeamNum != 2) return;
            if (!SleeperEngine.IsAlive(target) || target.TeamNum != 2) return;
            _engine.BotExecuteSuspectVote(bot, target);
        });
    }

    private CCSPlayerController PickTerroristVoteTarget(
        CCSPlayerController bot,
        BotMemory mem,
        List<CCSPlayerController> aliveTs,
        CCSPlayerController mole,
        CCSPlayerController decoy,
        bool existingVoteExists)
    {
        var candidates = aliveTs.Where(t => t.Slot != bot.Slot).ToList();
        if (candidates.Count == 0) return null;

        if (existingVoteExists && Random.Shared.NextDouble() < 0.70)
        {
            var topSlot = _engine.SuspectVotes
                .Where(kv => candidates.Any(c => c.Slot == kv.Value) && !mem.ClearedDecoys.Contains(kv.Value))
                .GroupBy(kv => kv.Value)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault(-1);

            var picked = candidates.FirstOrDefault(c => c.Slot == topSlot);
            if (picked != null) return picked;
        }

        var bestEvidence = mem.Suspicion
            .Where(kv => candidates.Any(c => c.Slot == kv.Key) && !mem.ClearedDecoys.Contains(kv.Key) && kv.Value >= 25f)
            .OrderByDescending(kv => kv.Value)
            .Select(kv => kv.Key)
            .FirstOrDefault(-1);

        if (bestEvidence >= 0)
            return candidates.FirstOrDefault(c => c.Slot == bestEvidence);

        double roll = Random.Shared.NextDouble();
        if (roll < 0.55 && mole != null && mole.Slot != bot.Slot && candidates.Any(c => c.Slot == mole.Slot))
            return mole;

        if (roll < 0.85 && decoy != null && decoy.Slot != bot.Slot && !mem.ClearedDecoys.Contains(decoy.Slot) && candidates.Any(c => c.Slot == decoy.Slot))
            return decoy;

        var nonCleared = candidates.Where(c => !mem.ClearedDecoys.Contains(c.Slot)).ToList();
        return nonCleared.Count > 0 ? nonCleared[Random.Shared.Next(nonCleared.Count)] : candidates[Random.Shared.Next(candidates.Count)];
    }

    private void TickMarkedSuspectCombat(List<CCSPlayerController> players, float now)
    {
        var marked = _engine.MarkedSuspect;
        if (marked == null || !marked.IsValid || !SleeperEngine.IsAlive(marked) || marked.TeamNum != 2) return;
        if (now < _markedSuspectFireReadyAt) return;

        var mp = SleeperEngine.GetPawn(marked);
        if (mp?.AbsOrigin == null) return;

        var mole = _engine.Mole;

        foreach (var bot in players.Where(p => p.IsBot && p.TeamNum == 2 && p.Slot != marked.Slot && SleeperEngine.IsAlive(p)))
        {
            if (mole != null && bot.Slot == mole.Slot) continue;

            var bp = SleeperEngine.GetPawn(bot);
            if (bp?.AbsOrigin == null) continue;

            float dist = Dist2D(bp.AbsOrigin, mp.AbsOrigin);
            float dz = MathF.Abs(bp.AbsOrigin.Z - mp.AbsOrigin.Z);
            if (dist > 480f || dz > 70f)
            {
                GetMemory(bot.Slot).AimAcquiredAt = -1f;
                continue;
            }

            var mem = GetMemory(bot.Slot);
            var pers = GetPersonality(bot);
            if (mem.AimAcquiredAt < 0f || mem.CurrentTargetSlot != marked.Slot)
            {
                mem.AimAcquiredAt = now;
                mem.CurrentTargetSlot = marked.Slot;
                continue;
            }

            if (now - mem.AimAcquiredAt < pers.ReactionTime) continue;
            if (now < mem.NextAttackTime) continue;

            float yaw = YawTo(bp.AbsOrigin, mp.AbsOrigin);
            bool facing = IsFacing(bp, mp.AbsOrigin, 0.35f);
            ZeroOrKeepVelocityWithYaw(bp, yaw);
            if (!facing)
            {
                mem.NextAttackTime = now + 0.25f;
                continue;
            }

            mem.NextAttackTime = now + 0.24f + (float)Random.Shared.NextDouble() * 0.20f;
            float hitChance = Math.Clamp(0.62f - (dist / 1000f), 0.22f, 0.58f);
            try { bp.EmitSound("Weapon_AK47.Single"); } catch { }

            if (Random.Shared.NextDouble() <= hitChance && mp.Health > 0)
            {
                int dmg = Math.Clamp((int)MathF.Round(12f + (float)Random.Shared.NextDouble() * 12f), 10, 24);
                int nextHp = Math.Max(0, mp.Health - dmg);
                mp.Health = nextHp;
                SleeperEngine.MarkDirty(mp, "CBaseEntity", "m_iHealth");

                if (nextHp <= 0)
                {
                    _pendingBotKills[marked.Slot] = (bot.Slot, now);
                    try { mp.CommitSuicide(false, true); } catch { }
                    break;
                }
            }
        }
    }

    // ---------- Counter-Terrorist bots ----------

    private string PickCtMeetLocation(CCSPlayerController bot)
    {
        var ownPlace = SleeperEngine.CleanPlaceName(SleeperEngine.GetPawn(bot)?.LastPlaceName);
        if (!string.IsNullOrWhiteSpace(ownPlace) && !ownPlace.Equals("an unknown area", StringComparison.OrdinalIgnoreCase))
            return ownPlace.ToLowerInvariant();

        var candidates = _placeCenters.Keys
            .Where(k => !string.IsNullOrWhiteSpace(k) && !k.Contains("spawn", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0) candidates = _placeCenters.Keys.ToList();
        return candidates.Count > 0 ? candidates[Random.Shared.Next(candidates.Count)] : null;
    }

    private void TickCtBots(List<CCSPlayerController> players, CCSPlayerController mole, CCSPlayerController decoy, CPlantedC4 bomb, float delta, float now)
    {
        var aliveCts = players.Where(p => p.TeamNum == 3 && SleeperEngine.IsAlive(p)).ToList();
        if (aliveCts.Count == 0) return;
        float liveElapsed = now - _livePlayStartTime;

        // CT bot initiates !meet <location> once per round before plant
        if (!_bombPlanted && !_ctMeetSentThisRound && !_ctMeetInFlight && now >= _ctNextMeetTry && now >= _engine.MeetCooldownUntil)
        {
            var ctBots = aliveCts.Where(p => p.IsBot).ToList();
            if (ctBots.Count > 0 && CanBotSpeakOnTeam(3, isCommand: true))
            {
                var chosen = ctBots[Random.Shared.Next(ctBots.Count)];
                var loc = PickCtMeetLocation(chosen);
                if (!string.IsNullOrWhiteSpace(loc))
                {
                    _ctMeetInFlight = true;
                    int gen = _roundGen;
                    SayTeamThenAction(chosen, $"!meet {loc}", 0.65f, 1.4f, isCommand: true, () =>
                    {
                        _ctMeetInFlight = false;
                        if (gen != _roundGen || !_engine.IsRoundLive || _freezeActive || !SleeperEngine.IsAlive(chosen) || chosen.TeamNum != 3) return;
                        if (!_engine.BotExecuteMeet(chosen, loc, out bool jammed, out bool onCooldown)) return;
                        if (onCooldown)
                        {
                            _ctNextMeetTry = Server.CurrentTime + 5f;
                            return;
                        }
                        if (jammed)
                        {
                            ScheduleTeamChat(chosen, 0.7f, 1.5f, "comms jammed couldnt send meet", isCommand: false,
                                bypassCooldown: true, stillValid: () => _engine.IsRoundLive && !_freezeActive);
                            _ctNextMeetTry = Server.CurrentTime + 11.5f + (float)Random.Shared.NextDouble() * 3.5f;
                        }
                    });
                }
                else
                {
                    _ctNextMeetTry = now + 3f;
                }
            }
        }

        // CT bots call !drone post-plant
        if (_bombPlanted && bomb != null && !_ctDroneInFlight && now >= _ctNextDroneTry && now >= _engine.DroneCooldownUntil)
        {
            var droneBots = aliveCts.Where(p => p.IsBot).ToList();
            if (droneBots.Count > 0 && CanBotSpeakOnTeam(3, isCommand: true))
            {
                var chosen = droneBots[Random.Shared.Next(droneBots.Count)];
                _ctDroneInFlight = true;
                _ctNextDroneTry = now + 12.0f + (float)Random.Shared.NextDouble() * 10.0f;

                int gen = _roundGen;
                SayTeamThenAction(chosen, Random.Shared.Next(2) == 0 ? "!drone" : "checking drone", 0.65f, 1.4f, isCommand: true, () =>
                {
                    _ctDroneInFlight = false;
                    if (gen != _roundGen || !_engine.IsRoundLive || _freezeActive || !SleeperEngine.IsAlive(chosen) || chosen.TeamNum != 3) return;

                    _engine.BotExecuteDrone(chosen, out bool jammed, out bool onCooldown, out var places, out int deceasedCount, out bool allDead);
                    if (onCooldown) return;
                    if (jammed)
                    {
                        ScheduleTeamChat(chosen, 0.7f, 1.5f, "comms jammed wasted drone", isCommand: false,
                            bypassCooldown: true, stillValid: () => _engine.IsRoundLive && !_freezeActive);
                        return;
                    }

                    BroadcastDroneIntelToCtBots(chosen, places, deceasedCount, allDead, announceInChat: true);
                });
            }
        }

        var aliveTs = players.Where(p => p.TeamNum == 2 && SleeperEngine.IsAlive(p)).ToList();

        foreach (var bot in aliveCts.Where(p => p.IsBot))
        {
            var mem = GetMemory(bot.Slot);
            var bp = SleeperEngine.GetPawn(bot);
            if (bp?.AbsOrigin == null) continue;

            // CT bots do not walk to the callout; the recipient bot handles that.
            // They only opportunistically note any T that turns up near the spot.
            if (!_bombPlanted && _activeMeetPos != null && now < _activeMeetUntil && Dist2D(bp.AbsOrigin, _activeMeetPos) <= 500f)
            {
                foreach (var t in aliveTs)
                {
                    if (_damagedCtSlots.Contains(t.Slot) || mem.ClearedPlainSlots.Contains(t.Slot)) continue;
                    var tp = SleeperEngine.GetPawn(t);
                    if (tp?.AbsOrigin != null && Dist2D(tp.AbsOrigin, _activeMeetPos) <= 240f && MathF.Abs(tp.AbsOrigin.Z - _activeMeetPos.Z) <= 85f)
                        _ctMeetArrivedTs.Add(t.Slot);
                }
            }

            if (liveElapsed >= 10.0f && now >= mem.NextGloveCheckTime)
            {
                mem.NextGloveCheckTime = now + 1.5f;

                if (mole != null && SleeperEngine.IsAlive(mole) && !mem.CheckedGloveSlots.Contains(mole.Slot))
                {
                    var mp = SleeperEngine.GetPawn(mole);
                    if (mp?.AbsOrigin != null &&
                        Dist2D(bp.AbsOrigin, mp.AbsOrigin) <= 195f &&
                        MathF.Abs(bp.AbsOrigin.Z - mp.AbsOrigin.Z) <= 60f &&
                        IsFacing(bp, mp.AbsOrigin, 0.74f))
                    {
                        if (Random.Shared.NextDouble() < 0.25)
                        {
                            mem.CheckedGloveSlots.Add(mole.Slot);
                            IdentifySleeperForCtBot(bot, mem, mole);
                        }
                    }
                }

                foreach (var sus in aliveTs)
                {
                    if (mole != null && sus.Slot == mole.Slot) continue;
                    if (mem.CheckedGloveSlots.Contains(sus.Slot)) continue;

                    var sp = SleeperEngine.GetPawn(sus);
                    if (sp?.AbsOrigin != null &&
                        Dist2D(bp.AbsOrigin, sp.AbsOrigin) <= 195f &&
                        MathF.Abs(bp.AbsOrigin.Z - sp.AbsOrigin.Z) <= 60f &&
                        IsFacing(bp, sp.AbsOrigin, 0.74f))
                    {
                        if (Random.Shared.NextDouble() < 0.25)
                        {
                            mem.CheckedGloveSlots.Add(sus.Slot);
                            mem.ClearedPlainSlots.Add(sus.Slot);

                            if (_ctMeetArrivedTs.Contains(sus.Slot) && !_ctClearedCalloutSlots.Contains(sus.Slot))
                            {
                                _ctClearedCalloutSlots.Add(sus.Slot);
                                int clearedId = sus.Slot;
                                ScheduleTeamChat(bot, 0.8f, 1.8f, $"{ShortName(sus.PlayerName)} has plain hands — decoy got the meet",
                                    isCommand: false, stillValid: () => _engine.IsRoundLive && !_freezeActive && FindPlayerBySlot(clearedId) != null);
                            }
                            AdoptClearForCtBots(sus.Slot);
                        }
                    }
                }
            }
        }

        TickCtDefuseAndGuard(aliveCts, bomb, delta, now);
    }

    private void TickCtDefuseAndGuard(List<CCSPlayerController> aliveCts, CPlantedC4 bomb, float delta, float now)
    {
        if (!_bombPlanted || bomb?.AbsOrigin == null)
        {
            CancelCtTakeoverDefuse();
            return;
        }

        bool sleeperOrDecoyDefusing = _engine.IsMoleDefusing || _engine.IsDecoyBarActive;
        int defuserSlot = _engine.IsMoleDefusing ? (_engine.Mole?.Slot ?? -1) :
                          _engine.IsDecoyBarActive ? (_engine.Decoy?.Slot ?? -1) : -1;

        var bombPos = bomb.AbsOrigin;
        float timeLeft = GetBombTimeLeft(bomb);

        if (sleeperOrDecoyDefusing && defuserSlot >= 0)
        {
            bool anyTrusts = aliveCts.Any(p => p.IsBot && GetMemory(p.Slot).BelievedSleeperSlot == defuserSlot);
            if (anyTrusts && timeLeft > 12f)
            {
                CancelCtTakeoverDefuse();
                return;
            }
        }

        bool knowSleeperDead = _sharedDroneAllDead || aliveCts.Any(p => p.IsBot && GetMemory(p.Slot).SleeperKnownDead);
        bool lowTime = timeLeft <= 14.5f;

        if (!knowSleeperDead && !lowTime)
        {
            CancelCtTakeoverDefuse();
            return;
        }

        if (now < _ctTakeoverBreakOffUntil)
        {
            CancelCtTakeoverDefuse();
            return;
        }

        var ctBots = aliveCts.Where(p => p.IsBot).ToList();
        if (ctBots.Count == 0) { CancelCtTakeoverDefuse(); return; }

        var chosen = ctBots.FirstOrDefault(p => p.Slot == _ctTakeoverDefuserSlot)
                     ?? ctBots.OrderBy(p => Dist2D(SleeperEngine.GetPawn(p)?.AbsOrigin ?? bombPos, bombPos)).First();

        _ctTakeoverDefuserSlot = chosen.Slot;
        var pawn = SleeperEngine.GetPawn(chosen);
        if (pawn?.AbsOrigin == null) { CancelCtTakeoverDefuse(); return; }

        float dist = Dist2D(pawn.AbsOrigin, bombPos);
        float dz = MathF.Abs(pawn.AbsOrigin.Z - bombPos.Z);
        if (dist <= 65f && dz <= 65f)
        {
            float needed = HasDefuserKit(chosen) ? 5.0f : 10.0f;
            if (!_ctTakeoverBarActive)
            {
                _ctTakeoverBarActive = true;
                _ctTakeoverProgress = 0f;
                SleeperEngine.PlayWorldSound("c4.disarmstart");
                _engine.BeginBotDefuseBar(pawn, needed);
            }

            _engine.HoldBotLikeDefuser(chosen, pawn);
            ZeroHorizontalVelocity(pawn, YawTo(pawn.AbsOrigin, bombPos));
            _ctTakeoverProgress += delta;

            if (_ctTakeoverProgress >= needed)
            {
                _ctTakeoverBarActive = false;
                _ctTakeoverDefuserSlot = -1;
                _engine.ReleaseBotDefuser(chosen, pawn);
                _engine.CompleteCtBotDefuse(chosen);
            }
        }
        else
        {
            if (_ctTakeoverBarActive) CancelCtTakeoverDefuse();
            if (dist <= 210f && dz <= 55f)
                SteerToward(chosen, pawn, bombPos, 215f, now);
        }
    }

    private void CancelCtTakeoverDefuse()
    {
        if (_ctTakeoverDefuserSlot >= 0)
        {
            var bot = FindPlayerBySlot(_ctTakeoverDefuserSlot);
            if (bot != null && _ctTakeoverBarActive)
                _engine.ReleaseBotDefuser(bot, SleeperEngine.GetPawn(bot));
        }
        _ctTakeoverDefuserSlot = -1;
        _ctTakeoverBarActive = false;
        _ctTakeoverProgress = 0f;
    }

    private void IdentifySleeperForCtBot(CCSPlayerController bot, BotMemory mem, CCSPlayerController mole)
    {
        mem.BelievedSleeperSlot = mole.Slot;

        if (!_ctGloveCalloutDone)
        {
            _ctGloveCalloutDone = true;
            int moleSlot = mole.Slot;
            ScheduleTeamChat(bot, 0.7f, 1.7f, $"yo {ShortName(mole.PlayerName)} has red gloves",
                isCommand: false,
                stillValid: () => _engine.IsRoundLive && !_freezeActive && SleeperEngine.IsAlive(FindPlayerBySlot(moleSlot)));
            AdoptGloveSightingForCtBots(mole.Slot);
        }
    }

    private void AdoptGloveSightingForCtBots(int sleeperSlot)
    {
        int gen = _roundGen;
        foreach (var ct in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 3))
        {
            int slot = ct.Slot;
            _host.AddTimer(1.8f + (float)Random.Shared.NextDouble() * 2.5f, () =>
            {
                if (gen != _roundGen || !_engine.IsRoundLive) return;
                GetMemory(slot).BelievedSleeperSlot = sleeperSlot;
            });
        }
    }

    private void AdoptClearForCtBots(int clearedSlot)
    {
        int gen = _roundGen;
        foreach (var ct in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 3))
        {
            int slot = ct.Slot;
            _host.AddTimer(1.8f + (float)Random.Shared.NextDouble() * 2.5f, () =>
            {
                if (gen != _roundGen || !_engine.IsRoundLive) return;
                GetMemory(slot).ClearedPlainSlots.Add(clearedSlot);
            });
        }
    }

    private void BroadcastDroneIntelToCtBots(CCSPlayerController reporter, IReadOnlyList<string> places, int deceasedCount, bool allDead, bool announceInChat)
    {
        _sharedDronePlaces.Clear();
        if (places != null) _sharedDronePlaces.AddRange(places);
        _sharedDroneDeceasedCount = deceasedCount;
        _sharedDroneAllDead = allDead;
        _sharedDroneTime = Server.CurrentTime;

        if (announceInChat && reporter != null && reporter.IsBot)
        {
            string msg;
            if (allDead)
                msg = deceasedCount >= 2 ? "drone says both targets are dead" : "drone says target is dead";
            else if (_sharedDronePlaces.Count == 2)
                msg = string.Equals(_sharedDronePlaces[0], _sharedDronePlaces[1], StringComparison.OrdinalIgnoreCase)
                    ? $"drone says both signals near {_sharedDronePlaces[0].ToLowerInvariant()}"
                    : $"drone says {_sharedDronePlaces[0].ToLowerInvariant()} and {_sharedDronePlaces[1].ToLowerInvariant()}";
            else if (_sharedDronePlaces.Count == 1 && deceasedCount > 0)
                msg = $"drone says one near {_sharedDronePlaces[0].ToLowerInvariant()}, other is dead";
            else if (_sharedDronePlaces.Count == 1)
                msg = $"drone says signal near {_sharedDronePlaces[0].ToLowerInvariant()}";
            else
                msg = "drone came back empty";

            ScheduleTeamChat(reporter, 0.8f, 1.8f, msg, isCommand: false, bypassCooldown: true,
                stillValid: () => _engine.IsRoundLive && !_freezeActive);
        }

        int gen = _roundGen;
        var copy = _sharedDronePlaces.ToList();
        foreach (var ct in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 3))
        {
            int slot = ct.Slot;
            _host.AddTimer(1.8f + (float)Random.Shared.NextDouble() * 2.5f, () =>
            {
                if (gen != _roundGen || !_engine.IsRoundLive) return;
                var mem = GetMemory(slot);
                mem.KnownDronePlaces.Clear();
                mem.KnownDronePlaces.AddRange(copy);
                mem.KnownDroneTime = Server.CurrentTime;
                if (allDead)
                {
                    mem.SleeperKnownDead = true;
                    mem.BelievedSleeperSlot = -1;
                }
            });
        }
    }

    // ---------- fire suppression ----------

    private void TickFireSuppression(List<CCSPlayerController> players)
    {
        var mole = _engine.Mole;

        foreach (var bot in players.Where(p => p.IsBot && SleeperEngine.IsAlive(p)))
        {
            var bp = SleeperEngine.GetPawn(bot);
            if (bp?.AbsOrigin == null) continue;

            if (bot.TeamNum == 3)
            {
                bool aimingProtected = false;
                float bestProtectedDist = float.MaxValue;
                float bestHostileDist = float.MaxValue;

                foreach (var t in players.Where(p => p.TeamNum == 2 && SleeperEngine.IsAlive(p)))
                {
                    var tp = SleeperEngine.GetPawn(t);
                    if (tp?.AbsOrigin == null) continue;
                    float dist = Dist2D(bp.AbsOrigin, tp.AbsOrigin);
                    if (dist > 1400f || MathF.Abs(bp.AbsOrigin.Z - tp.AbsOrigin.Z) > 180f) continue;

                    float diff = MathF.Abs(NormalizeYaw(YawTo(bp.AbsOrigin, tp.AbsOrigin) - GetYaw(bp)));
                    if (diff > 35f) continue;

                    if (ShouldCtBotProtect(bot, t))
                    {
                        aimingProtected = true;
                        if (dist < bestProtectedDist) bestProtectedDist = dist;
                    }
                    else if (dist < bestHostileDist)
                    {
                        bestHostileDist = dist;
                    }
                }

                if (aimingProtected && bestProtectedDist <= bestHostileDist)
                    LockBotFire(bot, 15);
            }
            else if (mole != null && bot.Slot == mole.Slot)
            {
                // Unconditionally prevent the Sleeper bot from firing at CTs (leave C4 unlocked to plant)
                LockBotFire(bot, 15, skipC4: true);
            }
            else if (!_bombPlanted && _recipientMeetSlot == bot.Slot && _recipientMeetPos != null && Server.CurrentTime < _recipientMeetUntil &&
                     Dist2D(bp.AbsOrigin, _recipientMeetPos) <= 260f &&
                     (_engine.MarkedSuspect == null || _engine.MarkedSuspect.Slot != bot.Slot))
            {
                // Decoy bot holding fire while responding to a misrouted !meet message
                LockBotFire(bot, 15, skipC4: true);
            }
        }
    }

    private bool ShouldCtBotProtect(CCSPlayerController ctBot, CCSPlayerController tTarget)
    {
        if (_engine.IsMoleWonRound && _engine.Mole != null && tTarget.Slot == _engine.Mole.Slot)
            return true;

        var mem = GetMemory(ctBot.Slot);

        // Always protect the player we believe is the real Sleeper
        if (mem.BelievedSleeperSlot == tTarget.Slot)
            return true;

        // Protect an unhostile T who showed up to the active !meet spot until cleared as plain hands
        if (!_damagedCtSlots.Contains(tTarget.Slot) &&
            !mem.ClearedPlainSlots.Contains(tTarget.Slot) &&
            _ctMeetArrivedTs.Contains(tTarget.Slot) &&
            Server.CurrentTime < _activeMeetUntil + 10f)
        {
            return true;
        }

        return false;
    }

    private static void LockBotFire(CCSPlayerController bot, int ticks, bool skipC4 = false)
    {
        var pawn = SleeperEngine.GetPawn(bot);
        var weapon = pawn?.WeaponServices?.ActiveWeapon?.Value;
        if (weapon == null || !weapon.IsValid) return;
        if (skipC4 && string.Equals(weapon.DesignerName, "weapon_c4", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            int targetTick = Server.TickCount + ticks;
            if (weapon.NextPrimaryAttackTick < targetTick)
            {
                weapon.NextPrimaryAttackTick = targetTick;
                SleeperEngine.MarkDirty(weapon, "CBasePlayerWeapon", "m_nNextPrimaryAttackTick");
            }
            if (weapon.NextSecondaryAttackTick < targetTick)
            {
                weapon.NextSecondaryAttackTick = targetTick;
                SleeperEngine.MarkDirty(weapon, "CBasePlayerWeapon", "m_nNextSecondaryAttackTick");
            }
        }
        catch { }
    }

    internal static void RefundDamageDirect(CCSPlayerController victim, int dmgHealth, int dmgArmor) =>
        RefundDamage(victim, dmgHealth, dmgArmor);

    private static void RefundDamage(CCSPlayerController victim, int dmgHealth, int dmgArmor)
    {
        var vp = SleeperEngine.GetPawn(victim);
        if (vp == null || vp.Health <= 0) return;
        try
        {
            if (dmgHealth > 0)
            {
                int maxHp = vp.MaxHealth > 0 ? vp.MaxHealth : 100;
                vp.Health = Math.Min(maxHp, vp.Health + dmgHealth);
                SleeperEngine.MarkDirty(vp, "CBaseEntity", "m_iHealth");
            }
            if (dmgArmor > 0)
            {
                vp.ArmorValue = Math.Min(100, vp.ArmorValue + dmgArmor);
                SleeperEngine.MarkDirty(vp, "CCSPlayerPawn", "m_ArmorValue");
            }
        }
        catch { }
    }

    // ---------- team chat helpers (with global team pacing) ----------

    private bool CanBotSpeakOnTeam(int team, bool isCommand)
    {
        float last = team == 2 ? _lastTChatAt : _lastCtChatAt;
        float minGap = isCommand ? 3.2f : 5.5f;
        return (Server.CurrentTime - last) >= minGap;
    }

    private bool TrySayTeam(CCSPlayerController bot, string message, bool isCommand, bool bypassCooldown = false)
    {
        if (bot == null || !bot.IsValid || string.IsNullOrWhiteSpace(message)) return false;
        if (!bypassCooldown && !CanBotSpeakOnTeam(bot.TeamNum, isCommand)) return false;

        if (bot.TeamNum == 2) _lastTChatAt = Server.CurrentTime;
        else if (bot.TeamNum == 3) _lastCtChatAt = Server.CurrentTime;

        string tag = bot.TeamNum == 2 ? $"{Orange}(Terrorist){Default}" : $"{LightBlue}(Counter-Terrorist){Default}";
        string line = $" {tag} {bot.PlayerName}: {message}";

        foreach (var p in GetValidPlayers().Where(x => x.TeamNum == bot.TeamNum && !x.IsBot))
            p.PrintToChat(line);
        return true;
    }

    private void ScheduleTeamChat(
        CCSPlayerController bot,
        float minDelay,
        float maxDelay,
        string message,
        bool isCommand = false,
        bool bypassCooldown = false,
        Func<bool> stillValid = null)
    {
        int gen = _roundGen;
        int slot = bot.Slot;
        float delay = minDelay + (float)Random.Shared.NextDouble() * (maxDelay - minDelay);
        _host.AddTimer(delay, () =>
        {
            if (gen != _roundGen || !_engine.IsRoundLive || _freezeActive) return;
            if (stillValid != null && !stillValid()) return;
            var b = FindPlayerBySlot(slot);
            if (b == null || !b.IsValid || !SleeperEngine.IsAlive(b)) return;
            TrySayTeam(b, message, isCommand, bypassCooldown);
        });
    }

    private void SayTeamThenAction(CCSPlayerController bot, string message, float minExecDelay, float maxExecDelay, bool isCommand, Action action)
    {
        if (!TrySayTeam(bot, message, isCommand, bypassCooldown: false)) return;
        int gen = _roundGen;
        float delay = minExecDelay + (float)Random.Shared.NextDouble() * (maxExecDelay - minExecDelay);
        _host.AddTimer(delay, () =>
        {
            if (gen != _roundGen || !_engine.IsRoundLive || _freezeActive) return;
            action?.Invoke();
        });
    }

    // ---------- learned nav graph & steering ----------

    private void UpdateNavGraph(List<CCSPlayerController> players)
    {
        foreach (var p in players)
        {
            if (!SleeperEngine.IsAlive(p)) continue;
            var pawn = SleeperEngine.GetPawn(p);
            if (pawn?.AbsOrigin != null) RecordNavNode(p.Slot, pawn.AbsOrigin, pawn.LastPlaceName);
        }
    }

    private void RecordNavNode(int slot, Vector pos, string rawPlace)
    {
        string cleanPlace = SleeperEngine.CleanPlaceName(rawPlace);
        bool validPlace = !string.IsNullOrWhiteSpace(cleanPlace) && !cleanPlace.Equals("an unknown area", StringComparison.OrdinalIgnoreCase);

        if (validPlace)
        {
            string key = cleanPlace.ToLowerInvariant();
            if (!_placeCenters.TryGetValue(key, out var avg))
            {
                _placeCenters[key] = new Vector(pos.X, pos.Y, pos.Z);
                _placeCounts[key] = 1;
            }
            else
            {
                int n = _placeCounts[key] + 1;
                _placeCounts[key] = n;
                float w = 1f / Math.Min(n, 40);
                avg.X += (pos.X - avg.X) * w;
                avg.Y += (pos.Y - avg.Y) * w;
                avg.Z += (pos.Z - avg.Z) * w;
            }
        }

        int nodeIdx = -1;
        float bestDist = 85f;

        for (int i = 0; i < _navNodes.Count; i++)
        {
            var n = _navNodes[i];
            float d = Dist2D(pos, n);
            if (d < bestDist && MathF.Abs(pos.Z - n.Z) <= 45f)
            {
                bestDist = d;
                nodeIdx = i;
            }
        }

        if (nodeIdx < 0)
        {
            if (_navNodes.Count < 600)
            {
                nodeIdx = _navNodes.Count;
                _navNodes.Add(new Vector(pos.X, pos.Y, pos.Z));
                _navPlaces.Add(validPlace ? cleanPlace.ToLowerInvariant() : "");
                _navAdj.Add(new List<int>());
            }
            else
            {
                float fallbackBest = 140f;
                for (int i = 0; i < _navNodes.Count; i++)
                {
                    var n = _navNodes[i];
                    float d = Dist2D(pos, n);
                    if (d < fallbackBest && MathF.Abs(pos.Z - n.Z) <= 70f)
                    {
                        fallbackBest = d;
                        nodeIdx = i;
                    }
                }
            }
        }
        else if (validPlace && string.IsNullOrEmpty(_navPlaces[nodeIdx]))
        {
            _navPlaces[nodeIdx] = cleanPlace.ToLowerInvariant();
        }

        if (nodeIdx < 0) return;

        if (_lastPlayerNode.TryGetValue(slot, out int prev) && prev >= 0 && prev != nodeIdx && prev < _navNodes.Count)
        {
            if (Dist2D(_navNodes[prev], _navNodes[nodeIdx]) <= 260f && MathF.Abs(_navNodes[prev].Z - _navNodes[nodeIdx].Z) <= 95f)
            {
                if (!_navAdj[prev].Contains(nodeIdx)) _navAdj[prev].Add(nodeIdx);
                if (!_navAdj[nodeIdx].Contains(prev)) _navAdj[nodeIdx].Add(prev);
            }
        }

        _lastPlayerNode[slot] = nodeIdx;
    }

    // Turns whatever the CT typed into the closest real callout + position.
    internal bool TryAutocorrectMeetLocation(string raw, CCSPlayerController sender, out string canonical, out Vector pos)
    {
        canonical = null;
        pos = null;

        string q = NormalizeMeetToken(raw);
        if (q.Length == 0) return false;

        if (MeetAliases.TryGetValue(q, out var alias)) q = alias;

        // 1. Exact callout
        if (_placeCenters.TryGetValue(q, out var exact))
        {
            canonical = FormatCallout(q);
            pos = new Vector(exact.X, exact.Y, exact.Z);
            return true;
        }

        // 2. Best fuzzy callout
        string bestKey = null;
        double bestScore = 0.0;
        foreach (var key in _placeCenters.Keys)
        {
            double score = ScoreCalloutMatch(q, key);
            if (score > bestScore) { bestScore = score; bestKey = key; }
        }

        if (bestKey != null && bestScore >= 0.60 && _placeCenters.TryGetValue(bestKey, out var best))
        {
            canonical = FormatCallout(bestKey);
            pos = new Vector(best.X, best.Y, best.Z);
            return true;
        }

        // 3. Any learned nav node whose place name is close
        for (int i = 0; i < _navPlaces.Count && i < _navNodes.Count; i++)
        {
            if (string.IsNullOrEmpty(_navPlaces[i])) continue;
            if (ScoreCalloutMatch(q, _navPlaces[i]) >= 0.78)
            {
                var n = _navNodes[i];
                canonical = FormatCallout(_navPlaces[i]);
                pos = new Vector(n.X, n.Y, n.Z);
                return true;
            }
        }

        // 4. Fall back to the sender's own position, keeping the corrected text
        var sp = SleeperEngine.GetPawn(sender)?.AbsOrigin;
        if (sp != null)
        {
            canonical = FormatCallout(q);
            pos = new Vector(sp.X, sp.Y, sp.Z);
            return true;
        }
        return false;
    }

    private static double ScoreCalloutMatch(string q, string key)
    {
        if (string.IsNullOrEmpty(key)) return 0.0;
        if (string.Equals(q, key, StringComparison.OrdinalIgnoreCase)) return 1.0;
        if (key.Contains(q, StringComparison.OrdinalIgnoreCase))
            return 0.82 + 0.18 * ((double)q.Length / Math.Max(1, key.Length));
        if (q.Contains(key, StringComparison.OrdinalIgnoreCase)) return 0.74;

        var qt = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var kt = key.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int hits = 0;
        foreach (var tok in qt)
        {
            if (tok.Length < 2) continue;
            foreach (var k in kt)
            {
                if (k.StartsWith(tok, StringComparison.OrdinalIgnoreCase) || Levenshtein(tok, k) <= 1)
                {
                    hits++;
                    break;
                }
            }
        }
        if (hits > 0) return Math.Min(0.80, 0.45 + 0.15 * hits);

        int dist = Levenshtein(q, key);
        int maxLen = Math.Max(q.Length, key.Length);
        if (maxLen == 0) return 0.0;
        double sim = 1.0 - (double)dist / maxLen;
        return sim >= 0.62 ? sim * 0.6 : 0.0;
    }

    private static string NormalizeMeetToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c == ' ') sb.Append(c);
            else if (c == '-' || c == '_' || c == '/' || c == ',') sb.Append(' ');
        }
        var s = sb.ToString();
        while (s.Contains("  ")) s = s.Replace("  ", " ");
        return s.Trim();
    }

    private static string FormatCallout(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return key ?? "";
        var words = key.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
            words[i] = words[i].Length <= 1
                ? words[i].ToUpperInvariant()
                : char.ToUpperInvariant(words[i][0]) + words[i].Substring(1);
        return string.Join(' ', words);
    }

    private static int Levenshtein(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    private List<Vector> FindNavPath(Vector start, Vector goal)
    {
        int startIdx = FindClosestNavNode(start, 550f, 120f);
        int goalIdx = FindClosestNavNode(goal, 400f, 120f);

        if (startIdx < 0 || goalIdx < 0 || startIdx == goalIdx)
            return new List<Vector> { new Vector(goal.X, goal.Y, goal.Z) };

        var queue = new Queue<int>();
        var cameFrom = new Dictionary<int, int>();
        queue.Enqueue(startIdx);
        cameFrom[startIdx] = -1;
        bool found = false;

        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            if (cur == goalIdx) { found = true; break; }
            foreach (var next in _navAdj[cur])
            {
                if (!cameFrom.ContainsKey(next))
                {
                    cameFrom[next] = cur;
                    queue.Enqueue(next);
                }
            }
        }

        if (!found)
            return new List<Vector> { new Vector(goal.X, goal.Y, goal.Z) };

        var path = new List<Vector>();
        for (int c = goalIdx; c != -1; c = cameFrom[c])
            path.Add(_navNodes[c]);
        path.Reverse();
        path.Add(new Vector(goal.X, goal.Y, goal.Z));
        return path;
    }

    private int FindClosestNavNode(Vector pos, float maxDist2D, float maxDz)
    {
        int bestIdx = -1;
        float bestDist3D = float.MaxValue;
        for (int i = 0; i < _navNodes.Count; i++)
        {
            var n = _navNodes[i];
            if (Dist2D(pos, n) > maxDist2D || MathF.Abs(pos.Z - n.Z) > maxDz) continue;
            float d3 = Dist3D(pos, n);
            if (d3 < bestDist3D)
            {
                bestDist3D = d3;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private void SteerSmartToward(CCSPlayerController bot, CCSPlayerPawn pawn, Vector goal, float speed, float now, List<Vector> path, ref float nextPathTime)
    {
        if (pawn?.AbsOrigin == null || goal == null) return;

        if (path.Count == 0 || now >= nextPathTime || Dist2D(path[^1], goal) > 120f)
        {
            var newPath = FindNavPath(pawn.AbsOrigin, goal);
            path.Clear();
            path.AddRange(newPath);
            nextPathTime = now + 1.2f;
        }

        while (path.Count > 1 && Dist2D(pawn.AbsOrigin, path[0]) <= 75f && MathF.Abs(pawn.AbsOrigin.Z - path[0].Z) <= 65f)
            path.RemoveAt(0);

        var targetWp = path.Count > 0 ? path[0] : goal;
        bool repath = false;
        SteerTowardWithSlide(bot, pawn, targetWp, speed, now, () => repath = true);
        if (repath) nextPathTime = 0f;
    }

    private void SteerTowardWithSlide(CCSPlayerController bot, CCSPlayerPawn pawn, Vector goal, float speed, float now, Action onRepeatedStuck)
    {
        if (pawn?.AbsOrigin == null || goal == null) return;

        if (!_stuck.TryGetValue(bot.Slot, out var st))
        {
            st = new StuckState
            {
                LastPos = new Vector(pawn.AbsOrigin.X, pawn.AbsOrigin.Y, pawn.AbsOrigin.Z),
                LastCheckTime = now
            };
            _stuck[bot.Slot] = st;
        }

        if (now - st.LastCheckTime >= 0.35f)
        {
            float moved = Dist2D(pawn.AbsOrigin, st.LastPos);
            st.LastPos = new Vector(pawn.AbsOrigin.X, pawn.AbsOrigin.Y, pawn.AbsOrigin.Z);
            st.LastCheckTime = now;

            if (moved < 16f)
            {
                st.SlideStep = (st.SlideStep + 1) % 6;
                st.SlideUntil = now + 0.65f;
                st.StuckCount++;
                if (st.StuckCount >= 3)
                {
                    st.StuckCount = 0;
                    onRepeatedStuck?.Invoke();
                }
            }
            else if (now >= st.SlideUntil)
            {
                st.StuckCount = 0;
            }
        }

        float baseYaw = YawTo(pawn.AbsOrigin, goal);
        float moveYaw = baseYaw;
        if (now < st.SlideUntil)
        {
            float[] offsets = { 55f, -55f, 95f, -95f, 135f, -135f };
            moveYaw = NormalizeYaw(baseYaw + offsets[st.SlideStep % offsets.Length]);
        }

        ApplyVelocityYaw(pawn, moveYaw, baseYaw, speed);
    }

    private void SteerToward(CCSPlayerController bot, CCSPlayerPawn pawn, Vector goal, float speed, float now)
    {
        if (pawn?.AbsOrigin == null || goal == null) return;

        if (!_stuck.TryGetValue(bot.Slot, out var st))
        {
            st = new StuckState
            {
                LastPos = new Vector(pawn.AbsOrigin.X, pawn.AbsOrigin.Y, pawn.AbsOrigin.Z),
                LastCheckTime = now
            };
            _stuck[bot.Slot] = st;
        }

        if (now < st.YieldUntil)
            return;

        if (now - st.LastCheckTime >= 0.45f)
        {
            float moved = Dist2D(pawn.AbsOrigin, st.LastPos);
            st.LastPos = new Vector(pawn.AbsOrigin.X, pawn.AbsOrigin.Y, pawn.AbsOrigin.Z);
            st.LastCheckTime = now;

            if (moved < 18f)
            {
                st.YieldUntil = now + 4.0f;
                return;
            }
        }

        float yaw = YawTo(pawn.AbsOrigin, goal);
        ApplyVelocityYaw(pawn, yaw, yaw, speed);
    }

    private void SteerAwayFrom(CCSPlayerController bot, CCSPlayerPawn pawn, Vector danger, float speed, float now)
    {
        if (pawn?.AbsOrigin == null || danger == null) return;
        if (_stuck.TryGetValue(bot.Slot, out var st) && now < st.YieldUntil) return;

        float awayYaw = NormalizeYaw(YawTo(pawn.AbsOrigin, danger) + 180f);
        ApplyVelocityYaw(pawn, awayYaw, awayYaw, speed);
    }

    private static void ApplyVelocityYaw(CCSPlayerPawn pawn, float moveYaw, float lookYaw, float speed)
    {
        try
        {
            float rad = moveYaw * (MathF.PI / 180f);
            float vz = pawn.AbsVelocity?.Z ?? 0f;
            var vel = new Vector(MathF.Cos(rad) * speed, MathF.Sin(rad) * speed, vz);
            pawn.Teleport(null, new QAngle(0f, lookYaw, 0f), vel);
        }
        catch { }
    }

    private static void ZeroHorizontalVelocity(CCSPlayerPawn pawn, float lookYaw)
    {
        try
        {
            float vz = pawn.AbsVelocity?.Z ?? 0f;
            pawn.Teleport(null, new QAngle(0f, lookYaw, 0f), new Vector(0f, 0f, vz));
        }
        catch { }
    }

    private static void ZeroOrKeepVelocityWithYaw(CCSPlayerPawn pawn, float lookYaw)
    {
        try { pawn.Teleport(null, new QAngle(0f, lookYaw, 0f), null); }
        catch { }
    }

    // ---------- caches & helpers ----------

    private bool CarrierHasLeftSpawn(Vector carrierPos, float now)
    {
        if (carrierPos == null) return false;
        if (now - _livePlayStartTime >= 28.0f) return true;
        return _carrierSpawnPos != null && Dist2D(carrierPos, _carrierSpawnPos) >= 280f;
    }

    private void CacheBombSites()
    {
        try
        {
            foreach (var ent in Utilities.FindAllEntitiesByDesignerName<CBaseEntity>("func_bomb_target"))
            {
                if (ent != null && ent.IsValid && ent.AbsOrigin != null)
                    _bombSites.Add(new Vector(ent.AbsOrigin.X, ent.AbsOrigin.Y, ent.AbsOrigin.Z));
            }
        }
        catch { }
    }

    private void UpdateBombCarrierCache(List<CCSPlayerController> players)
    {
        _cachedCarrierSlot = -1;
        foreach (var t in players.Where(p => p.TeamNum == 2 && SleeperEngine.IsAlive(p)))
        {
            var pawn = SleeperEngine.GetPawn(t);
            var weapons = pawn?.WeaponServices?.MyWeapons;
            if (weapons == null) continue;
            foreach (var handle in weapons)
            {
                var w = handle?.Value;
                if (w != null && w.IsValid && string.Equals(w.DesignerName, "weapon_c4", StringComparison.OrdinalIgnoreCase))
                {
                    _cachedCarrierSlot = t.Slot;
                    if (_carrierSpawnPos == null && pawn.AbsOrigin != null)
                        _carrierSpawnPos = new Vector(pawn.AbsOrigin.X, pawn.AbsOrigin.Y, pawn.AbsOrigin.Z);
                    return;
                }
            }
        }
    }

    private BotPersonality GetPersonality(CCSPlayerController bot)
    {
        string key = string.IsNullOrWhiteSpace(bot.PlayerName) ? $"slot_{bot.Slot}" : bot.PlayerName;
        if (!_personalities.TryGetValue(key, out var p))
        {
            p = new BotPersonality
            {
                ReactionTime = 0.30f + (float)Random.Shared.NextDouble() * 0.60f,
                Chattiness = 0.15f + (float)Random.Shared.NextDouble() * 0.70f,
                Paranoia = 0.20f + (float)Random.Shared.NextDouble() * 0.65f,
                Caution = 0.25f + (float)Random.Shared.NextDouble() * 0.70f,
                Attention = 0.25f + (float)Random.Shared.NextDouble() * 0.65f
            };
            _personalities[key] = p;
        }
        return p;
    }

    private BotMemory GetMemory(int slot)
    {
        if (!_memories.TryGetValue(slot, out var mem))
        {
            mem = new BotMemory();
            _memories[slot] = mem;
        }
        return mem;
    }

    private static void AddSuspicion(BotMemory mem, int targetSlot, float delta)
    {
        if (mem.ClearedDecoys.Contains(targetSlot) && delta > 0f) return;
        mem.Suspicion.TryGetValue(targetSlot, out float cur);
        mem.Suspicion[targetSlot] = Math.Clamp(cur + delta, -100f, 120f);
    }

    private void ReleaseAllBotUse()
    {
        foreach (var slot in _holdingUseSlots.ToList())
        {
            var b = FindPlayerBySlot(slot);
            if (b != null) _engine.ReleaseBotDefuser(b, SleeperEngine.GetPawn(b));
        }
        _holdingUseSlots.Clear();
    }

    private static List<CCSPlayerController> GetValidPlayers() =>
        Utilities.GetPlayers().Where(p => p != null && p.IsValid).ToList();

    private static CCSPlayerController FindPlayerBySlot(int slot) =>
        Utilities.GetPlayers().FirstOrDefault(p => p != null && p.IsValid && p.Slot == slot);

    private static CPlantedC4 FindPlantedBomb() =>
        Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4").FirstOrDefault();

    private static float GetBombTimeLeft(CPlantedC4 bomb)
    {
        if (bomb == null) return 99f;
        try { return Math.Max(0f, bomb.C4Blow - Server.CurrentTime); }
        catch { return 30f; }
    }

    private static bool HasDefuserKit(CCSPlayerController p)
    {
        try
        {
            var items = SleeperEngine.GetPawn(p)?.ItemServices as CCSPlayer_ItemServices;
            return items != null && items.HasDefuser;
        }
        catch { return false; }
    }

    private static float Dist2D(Vector a, Vector b)
    {
        float dx = a.X - b.X;
        float dy = a.Y - b.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private static float Dist3D(Vector a, Vector b)
    {
        float dx = a.X - b.X;
        float dy = a.Y - b.Y;
        float dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static float YawTo(Vector from, Vector to) =>
        MathF.Atan2(to.Y - from.Y, to.X - from.X) * (180f / MathF.PI);

    private static float GetYaw(CCSPlayerPawn pawn)
    {
        try { if (pawn.EyeAngles != null) return pawn.EyeAngles.Y; } catch { }
        try { if (pawn.AbsRotation != null) return pawn.AbsRotation.Y; } catch { }
        return 0f;
    }

    private static bool IsFacing(CCSPlayerPawn viewer, Vector targetPos, float minDot)
    {
        if (viewer?.AbsOrigin == null || targetPos == null) return false;
        float dx = targetPos.X - viewer.AbsOrigin.X;
        float dy = targetPos.Y - viewer.AbsOrigin.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1f) return true;
        dx /= len; dy /= len;

        float rad = GetYaw(viewer) * (MathF.PI / 180f);
        float fx = MathF.Cos(rad);
        float fy = MathF.Sin(rad);
        return (fx * dx + fy * dy) >= minDot;
    }

    private static float NormalizeYaw(float deg)
    {
        while (deg > 180f) deg -= 360f;
        while (deg < -180f) deg += 360f;
        return deg;
    }

    private static string ShortName(string full)
    {
        if (string.IsNullOrWhiteSpace(full)) return "them";
        var parts = full.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return (parts.Length > 1 && parts[0].Equals("BOT", StringComparison.OrdinalIgnoreCase) ? parts[1] : parts[0]).ToLowerInvariant();
    }

    private static string GetUniqueNameQuery(CCSPlayerController target, List<CCSPlayerController> aliveTs)
    {
        var parts = target.PlayerName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0)
        {
            string candidate = parts[^1];
            int matches = aliveTs.Count(t => t.PlayerName.Contains(candidate, StringComparison.OrdinalIgnoreCase));
            if (matches == 1) return candidate;
        }
        return target.PlayerName.Trim();
    }
}
