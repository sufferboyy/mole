using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Utils;
using static CounterStrikeSharp.API.Modules.Utils.ChatColors;

namespace Sleeper;

public sealed class SleeperBotAI
{
    private readonly BasePlugin _host;
    private readonly SleeperEngine _engine;
    private readonly SleeperConfig _cfg;

    private int _roundGen;
    private float _roundStartTime;
    private float _rolesAssignedTime;
    private bool _rolesReady;

    // Shared caches updated on throttled intervals
    private float _nextCacheTime;
    private float _nextCombatTime;
    private readonly List<Vector> _bombSites = new();
    private int _cachedCarrierSlot = -1;
    private int _lastKnownCarrierSlot = -1;
    private float _carrierHoverCheckTime;

    // Bomb & combat tracking
    private bool _bombPlanted;
    private float _bombPlantedTime;
    private bool _bombStolenThisRound;
    private int _bombStolenFromSlot = -1;
    private int _bombStolenBySlot = -1;
    private Vector _bombStolenPos;
    private float _bombStolenTime;

    // Per-bot personalities (keyed by PlayerName so bots stay consistent across rounds)
    private readonly Dictionary<string, BotPersonality> _personalities = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, BotMemory> _memories = new();

    // Active button-hold overrides (replaces PlayerButtons.Use for bots)
    private readonly HashSet<int> _holdingUseSlots = new();

    // Sleeper round plan
    private enum SleeperPlan { BlendUntilPlant, StealAndPlant }
    private SleeperPlan _sleeperPlan = SleeperPlan.BlendUntilPlant;
    private float _sleeperPlantDelay;
    private float _sleeperNextDefuseTry;
    private float _sleeperRetreatUntil;
    private Vector _sleeperRetreatFrom;
    private float _sleeperScanYawBase;
    private bool _sleeperScanInit;
    private float _sleeperCarriedBombSince = -1f;
    private float _sleeperStealHoverSince = -1f;
    private float _sleeperStealReadyAt;
    private readonly Dictionary<int, float> _sleeperSelfDefenseUntil = new(); // ctSlot -> until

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

    // Shared CT / T awareness
    private readonly HashSet<int> _damagedCtSlots = new(); // T slots that have damaged a CT this round
    private readonly Dictionary<int, (int killerSlot, float time)> _pendingBotKills = new();
    private float _nextTeamJamAllowedCheck;
    private bool _ctIntelPulledOnce;
    private bool _ctIntelInFlight;
    private float _ctNextDroneTry;
    private bool _ctDroneInFlight;
    private string _sharedDronePlace;
    private bool _sharedDroneDeceased;
    private float _sharedDroneTime = -1f;
    private int _ctTakeoverDefuserSlot = -1;
    private float _ctTakeoverProgress;
    private bool _ctTakeoverBarActive;
    private float _ctTakeoverStartTime;
    private float _ctTakeoverBreakOffUntil;
    private float _lastDroneReadoutForT;
    private float _lastJamTriggeredForCt;

    // Stuck-detection per bot slot
    private readonly Dictionary<int, StuckState> _stuck = new();

    private sealed class BotPersonality
    {
        public float ReactionTime;   // 0.25 - 0.85s
        public float Chattiness;     // 0.15 - 0.95
        public float Paranoia;       // 0.20 - 0.95
        public float Caution;        // 0.20 - 0.95
        public float Attention;      // 0.25 - 0.95
    }

    private sealed class BotMemory
    {
        public float NextObserveTime;
        public float NextGloveCheckTime;
        public float NextVoteCheckTime;
        public float NextAttackTime;
        public float NextJamCheckTime;

        // T memory
        public readonly Dictionary<int, float> Suspicion = new();
        public readonly Dictionary<int, float> CarrierHoverTime = new();
        public readonly HashSet<int> ClearedDecoys = new();
        public bool CalledOutGloves;
        public bool CalledOutHover;
        public bool HasVoted;
        public int LastVotedSlot = -1;
        public bool HasPlannedStolenNotice;

        // CT memory
        public bool KnowsIntel;
        public readonly List<int> IntelSuspectSlots = new();
        public readonly HashSet<int> ClearedPlainSlots = new();
        public readonly HashSet<int> CheckedGloveSlots = new();
        public int BelievedSleeperSlot = -1;
        public bool SleeperKnownDead;
        public bool HoldsFireOnBothSuspects;
        public string KnownDronePlace;
        public float KnownDroneTime = -1f;
        public bool CalledOutPlainHands;
        public bool CalledOutGlovesCt;
        public bool TriedIntel;
        public bool FooledByDecoy;
        public float AimAcquiredAt = -1f;
        public int CurrentTargetSlot = -1;
    }

    private sealed class StuckState
    {
        public Vector LastPos;
        public float LastCheckTime;
        public float StuckSince = -1f;
        public float SidestepUntil;
        public float SidestepSign = 1f;
    }

    public SleeperBotAI(BasePlugin host, SleeperEngine engine, SleeperConfig cfg)
    {
        _host = host;
        _engine = engine;
        _cfg = cfg;
    }

    // ---------- lifecycle hooks ----------

    public void OnRoundStart()
    {
        _roundGen++;
        _roundStartTime = Server.CurrentTime;
        _rolesAssignedTime = 0f;
        _rolesReady = false;

        _nextCacheTime = 0f;
        _nextCombatTime = 0f;
        _cachedCarrierSlot = -1;
        _lastKnownCarrierSlot = -1;
        _carrierHoverCheckTime = 0f;
        _bombSites.Clear();
        CacheBombSites();

        _bombPlanted = false;
        _bombPlantedTime = 0f;
        _bombStolenThisRound = false;
        _bombStolenFromSlot = -1;
        _bombStolenBySlot = -1;
        _bombStolenPos = null;
        _bombStolenTime = 0f;

        _memories.Clear();
        _holdingUseSlots.Clear();
        _damagedCtSlots.Clear();
        _pendingBotKills.Clear();
        _stuck.Clear();
        _sleeperSelfDefenseUntil.Clear();

        _sleeperPlan = Random.Shared.Next(2) == 0 ? SleeperPlan.BlendUntilPlant : SleeperPlan.StealAndPlant;
        _sleeperPlantDelay = 2.0f + (float)Random.Shared.NextDouble() * 6.0f;
        _sleeperNextDefuseTry = 0f;
        _sleeperRetreatUntil = 0f;
        _sleeperRetreatFrom = null;
        _sleeperScanInit = false;
        _sleeperCarriedBombSince = -1f;
        _sleeperStealHoverSince = -1f;
        _sleeperStealReadyAt = 0f;

        _decoyMaxAttempts = Random.Shared.Next(2) == 0 ? 1 : 2;
        _decoyAttemptsUsed = 0;
        _decoyNextTry = 0f;
        _decoyCurrentHoldEnd = 0f;
        _decoyAttemptIsFull = false;
        _decoyCurrentlyHolding = false;
        _decoyHoldStartedAt = 0f;
        _decoyRetreatUntil = 0f;
        _decoyRetreatFrom = null;

        _nextTeamJamAllowedCheck = 0f;
        _ctIntelPulledOnce = false;
        _ctIntelInFlight = false;
        _ctNextDroneTry = 0f;
        _ctDroneInFlight = false;
        _sharedDronePlace = null;
        _sharedDroneDeceased = false;
        _sharedDroneTime = -1f;
        _ctTakeoverDefuserSlot = -1;
        _ctTakeoverProgress = 0f;
        _ctTakeoverBarActive = false;
        _ctTakeoverStartTime = 0f;
        _ctTakeoverBreakOffUntil = 0f;
        _lastDroneReadoutForT = -1f;
        _lastJamTriggeredForCt = -1f;
    }

    public void OnRoundEnd()
    {
        _roundGen++;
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
        _sleeperSelfDefenseUntil.Remove(slot);
        if (_ctTakeoverDefuserSlot == slot) CancelCtTakeoverDefuse();
    }

    public void OnRolesAssigned(CCSPlayerController mole, CCSPlayerController decoy, IReadOnlyList<string> intelSuspects)
    {
        _rolesReady = true;
        _rolesAssignedTime = Server.CurrentTime;

        var players = GetValidPlayers();
        foreach (var bot in players.Where(p => p.IsBot))
        {
            var pers = GetPersonality(bot);
            var mem = GetMemory(bot.Slot);

            mem.NextObserveTime = _rolesAssignedTime + 0.5f + (float)Random.Shared.NextDouble() * 1.2f;
            mem.NextGloveCheckTime = _rolesAssignedTime + 1.0f + (float)Random.Shared.NextDouble() * 1.5f;
            mem.NextVoteCheckTime = _rolesAssignedTime + 4.0f + (float)Random.Shared.NextDouble() * 6.0f;
            mem.NextJamCheckTime = _rolesAssignedTime + 6.0f + (float)Random.Shared.NextDouble() * 10.0f;
            mem.HoldsFireOnBothSuspects = pers.Paranoia >= 0.65f;
        }

        // Schedule CT bots to pull !intel staggered 1.5-5.5s after roles assign
        ScheduleCtIntelRun();

        if (mole != null && mole.IsBot)
        {
            var mp = GetPersonality(mole);
            _sleeperPlantDelay = 1.8f + mp.Caution * 4.5f + (float)Random.Shared.NextDouble() * 2.2f;
            _sleeperStealReadyAt = _rolesAssignedTime + 6.0f + (float)Random.Shared.NextDouble() * 10.0f;
            _engine.LogDebug($"Bot Sleeper {mole.PlayerName} plan={_sleeperPlan}");
        }

        if (decoy != null && decoy.IsBot)
        {
            _engine.LogDebug($"Bot Decoy {decoy.PlayerName} maxAttempts={_decoyMaxAttempts}");
        }
    }

    public void OnMoleInfected(CCSPlayerController newMole)
    {
        if (newMole == null || !newMole.IsValid || !newMole.IsBot) return;
        _sleeperPlan = SleeperPlan.BlendUntilPlant;
        _sleeperPlantDelay = 1.5f + (float)Random.Shared.NextDouble() * 3.0f;
        _sleeperNextDefuseTry = Server.CurrentTime + 1.0f;
        _sleeperRetreatUntil = 0f;
        _sleeperScanInit = false;
        _engine.LogDebug($"Bot {newMole.PlayerName} inherited Sleeper role via Infected mode.");
    }

    public void OnBombPlanted()
    {
        if (_bombPlanted) return;
        _bombPlanted = true;
        _bombPlantedTime = Server.CurrentTime;

        var now = Server.CurrentTime;
        _sleeperNextDefuseTry = now + _sleeperPlantDelay;
        _decoyNextTry = now + 2.5f + (float)Random.Shared.NextDouble() * 5.0f;
        _ctNextDroneTry = now + 2.0f + (float)Random.Shared.NextDouble() * 9.0f;
    }

    public void OnBombStolen(CCSPlayerController carrier, CCSPlayerController sleeper, Vector stealPos)
    {
        _bombStolenThisRound = true;
        _bombStolenFromSlot = carrier?.Slot ?? -1;
        _bombStolenBySlot = sleeper?.Slot ?? -1;
        _bombStolenPos = stealPos;
        _bombStolenTime = Server.CurrentTime;
        _sleeperCarriedBombSince = Server.CurrentTime;

        // Victim carrier bot notices roughly 10s later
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
                    if (gen != _roundGen || !_engine.IsRoundLive) return;
                    var c = FindPlayerBySlot(carrierSlot);
                    if (c == null || !SleeperEngine.IsAlive(c) || c.TeamNum != 2) return;

                    var lines = new[]
                    {
                        "wait where did the bomb go",
                        "yo someone stole c4 from me",
                        "huh bomb is gone someone took it"
                    };
                    SayTeam(c, lines[Random.Shared.Next(lines.Length)]);

                    // Slight suspicion bump on the thief if they were hovered nearby
                    if (suspectSlot >= 0 && suspectSlot != carrierSlot)
                        AddSuspicion(mem, suspectSlot, 25f + pers.Attention * 25f);
                });
            }
        }

        // Nearby T bots who were watching the carrier notice hovering
        foreach (var t in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 2 && SleeperEngine.IsAlive(p)))
        {
            if (t.Slot == _bombStolenBySlot || t.Slot == _bombStolenFromSlot) continue;
            var tp = SleeperEngine.GetPawn(t);
            if (tp?.AbsOrigin == null || stealPos == null) continue;
            if (Dist2D(tp.AbsOrigin, stealPos) <= 450f && IsFacing(tp, stealPos, 0.4f))
            {
                var mem = GetMemory(t.Slot);
                var pers = GetPersonality(t);
                if (Random.Shared.NextDouble() < 0.35 + pers.Attention * 0.4)
                    AddSuspicion(mem, _bombStolenBySlot, 30f + pers.Attention * 20f);
            }
        }
    }

    public void OnDefuseStarted(CCSPlayerController who, bool isRealSleeper)
    {
        if (who == null || !who.IsValid) return;
        var pawn = SleeperEngine.GetPawn(who);
        if (pawn?.AbsOrigin == null) return;

        var now = Server.CurrentTime;
        var players = GetValidPlayers();

        // T bots seeing someone hold E on the bomb become very suspicious
        foreach (var t in players.Where(p => p.IsBot && p.TeamNum == 2 && SleeperEngine.IsAlive(p)))
        {
            if (t.Slot == who.Slot) continue;
            var tp = SleeperEngine.GetPawn(t);
            if (tp?.AbsOrigin == null) continue;
            if (Dist2D(tp.AbsOrigin, pawn.AbsOrigin) <= 750f)
            {
                var mem = GetMemory(t.Slot);
                var pers = GetPersonality(t);
                AddSuspicion(mem, who.Slot, 45f + pers.Paranoia * 25f);
            }
        }

        // If real Sleeper is mid-defuse, trigger T bot jam urgency
        if (isRealSleeper)
            _nextTeamJamAllowedCheck = Math.Min(_nextTeamJamAllowedCheck, now + 0.5f + (float)Random.Shared.NextDouble() * 1.5f);

        // CT bots watching an intel suspect fake/real defuse can trust them (and genuinely get fooled by the Decoy!)
        foreach (var ct in players.Where(p => p.IsBot && p.TeamNum == 3 && SleeperEngine.IsAlive(p)))
        {
            var ctp = SleeperEngine.GetPawn(ct);
            if (ctp?.AbsOrigin == null) continue;
            if (Dist2D(ctp.AbsOrigin, pawn.AbsOrigin) > 850f) continue;

            var mem = GetMemory(ct.Slot);
            if (mem.ClearedPlainSlots.Contains(who.Slot)) continue;
            if (mem.BelievedSleeperSlot >= 0) continue;

            if (mem.IntelSuspectSlots.Contains(who.Slot) || !mem.KnowsIntel)
            {
                mem.BelievedSleeperSlot = who.Slot;
                if (!isRealSleeper) mem.FooledByDecoy = true;
            }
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
            _decoyRetreatUntil = Server.CurrentTime + 4.5f + (float)Random.Shared.NextDouble() * 5.0f;
            _decoyRetreatFrom = bombPos;
            _decoyNextTry = _decoyRetreatUntil + 2.0f + (float)Random.Shared.NextDouble() * 4.0f;
        }

        // T bots who witnessed the failed defuse cross the decoy off their suspect list
        foreach (var t in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 2 && SleeperEngine.IsAlive(p)))
        {
            if (t.Slot == decoy.Slot) continue;
            var tp = SleeperEngine.GetPawn(t);
            if (tp?.AbsOrigin == null || bombPos == null) continue;
            if (Dist2D(tp.AbsOrigin, bombPos) <= 850f)
            {
                var mem = GetMemory(t.Slot);
                mem.ClearedDecoys.Add(decoy.Slot);
                mem.Suspicion[decoy.Slot] = -100f;

                var pers = GetPersonality(t);
                if (Random.Shared.NextDouble() < pers.Chattiness)
                {
                    var name = ShortName(decoy.PlayerName);
                    ScheduleTeamChat(t, 0.8f, 2.0f, $"nah {name} failed defuse they decoy");
                }
            }
        }
    }

    public void OnDroneUsed(CCSPlayerController user, bool jammed, bool deceased, string place)
    {
        _lastDroneReadoutForT = Server.CurrentTime;
        if (jammed)
        {
            _lastJamTriggeredForCt = Server.CurrentTime;
            return;
        }

        BroadcastDroneIntelToCtBots(user, deceased, place, announceInChat: user == null || !user.IsBot);

        // T bots may react to a fresh drone readout by jamming soon
        _nextTeamJamAllowedCheck = Server.CurrentTime + 1.0f + (float)Random.Shared.NextDouble() * 2.5f;
    }

    public void OnHumanIntelUsed(CCSPlayerController human, bool jammed, IReadOnlyList<string> suspects)
    {
        if (jammed) return;
        _ctIntelPulledOnce = true;
        AdoptIntelForCtBots(suspects, delayMin: 0.8f, delayMax: 2.2f);
    }

    public void OnHumanSuspectVote(CCSPlayerController voter, CCSPlayerController target)
    {
        // Nudge T bots to check whether to converge on this vote
        var now = Server.CurrentTime;
        foreach (var t in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 2 && SleeperEngine.IsAlive(p)))
        {
            var mem = GetMemory(t.Slot);
            mem.NextVoteCheckTime = Math.Min(mem.NextVoteCheckTime, now + 1.2f + (float)Random.Shared.NextDouble() * 3.0f);
        }
    }

    public void OnPlayerDeath(CCSPlayerController victim, CCSPlayerController killer)
    {
        if (victim == null) return;
        _holdingUseSlots.Remove(victim.Slot);
        if (_ctTakeoverDefuserSlot == victim.Slot) CancelCtTakeoverDefuse();

        // If a CT bot already identified this player as their believed Sleeper, they see them die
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

    /// <summary>
    /// Called from SleeperEngine.OnPlayerHurt. Returns true if damage was refunded (suppressed).
    /// </summary>
    public bool OnPlayerHurtCheckProtection(CCSPlayerController attacker, CCSPlayerController victim, int dmgHealth, int dmgArmor)
    {
        var now = Server.CurrentTime;
        var mole = _engine.Mole;

        // Track T damaging CT -> removes CT suspect protection; opens Sleeper self-defense if needed
        if (attacker.TeamNum == 2 && victim.TeamNum == 3)
        {
            _damagedCtSlots.Add(attacker.Slot);

            // Nearby T bots trust a T who is shooting CTs
            var vp = SleeperEngine.GetPawn(victim);
            if (vp?.AbsOrigin != null)
            {
                foreach (var t in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 2 && SleeperEngine.IsAlive(p)))
                {
                    if (t.Slot == attacker.Slot) continue;
                    var tp = SleeperEngine.GetPawn(t);
                    if (tp?.AbsOrigin != null && Dist2D(tp.AbsOrigin, vp.AbsOrigin) <= 950f)
                        AddSuspicion(GetMemory(t.Slot), attacker.Slot, -12f);
                }
            }

            // If Sleeper bot hit a CT outside self-defense, refund it so Sleeper keeps cover
            if (attacker.IsBot && mole != null && attacker.Slot == mole.Slot && !IsSleeperSelfDefenseAllowed(attacker, victim.Slot))
            {
                RefundDamage(victim, dmgHealth, dmgArmor);
                LockBotFire(attacker, 40);
                return true;
            }
        }

        // If Sleeper bot gets shot while defusing, break off and retry later
        if (mole != null && victim.Slot == mole.Slot && mole.IsBot)
        {
            if (attacker.TeamNum == 3)
                _sleeperSelfDefenseUntil[attacker.Slot] = now + 5.0f;

            if (_engine.IsMoleDefusing)
            {
                _holdingUseSlots.Remove(mole.Slot);
                _sleeperRetreatUntil = now + 2.5f + (float)Random.Shared.NextDouble() * 3.0f;
                _sleeperRetreatFrom = SleeperEngine.GetPawn(attacker)?.AbsOrigin;
                _sleeperNextDefuseTry = _sleeperRetreatUntil + 1.0f;
            }
        }

        // If CT bot is taking over defuse and gets shot, briefly break off unless clock is critical
        if (victim.IsBot && victim.Slot == _ctTakeoverDefuserSlot && _ctTakeoverBarActive)
        {
            var bomb = FindPlantedBomb();
            float timeLeft = GetBombTimeLeft(bomb);
            float needed = HasDefuserKit(victim) ? 6.5f : 11.5f;
            if (timeLeft > needed)
            {
                CancelCtTakeoverDefuse();
                _ctTakeoverBreakOffUntil = now + 2.5f + (float)Random.Shared.NextDouble() * 2.0f;
            }
        }

        // CT bot damage-refund backup for protected Sleeper / suspects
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
        if (!_engine.IsRoundLive) return;
        var now = Server.CurrentTime;
        var plantedBomb = plantedBombEntity as CPlantedC4 ?? FindPlantedBomb();

        if (plantedBomb != null && !_bombPlanted)
            OnBombPlanted();

        var players = GetValidPlayers();

        // Throttled caches (every 0.25s)
        if (now >= _nextCacheTime)
        {
            _nextCacheTime = now + 0.25f;
            UpdateBombCarrierCache(players);
            if (_bombSites.Count == 0) CacheBombSites();
        }

        // Every-tick fire suppression (CTs protecting suspects + Sleeper holding fire on CTs)
        TickFireSuppression(players);

        // Role behaviors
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

        // Throttled T-bot hunting combat against marked suspect (every 0.12s)
        if (now >= _nextCombatTime)
        {
            _nextCombatTime = now + 0.12f;
            TickMarkedSuspectCombat(players, now);
        }
    }

    // ---------- Sleeper bot ----------

    private void TickSleeperBot(CCSPlayerController bot, CPlantedC4 bomb, List<CCSPlayerController> players, float now)
    {
        var pawn = SleeperEngine.GetPawn(bot);
        if (pawn?.AbsOrigin == null) return;

        // Currently holding defuse on planted bomb
        if (_engine.IsMoleDefusing && bomb != null && _holdingUseSlots.Contains(bot.Slot))
        {
            ScanEntrancesWhileDefusing(bot, pawn, bomb.AbsOrigin, players, now);
            return;
        }

        // Retreat window after taking damage
        if (now < _sleeperRetreatUntil && _sleeperRetreatFrom != null)
        {
            _holdingUseSlots.Remove(bot.Slot);
            SteerAwayFrom(bot, pawn, _sleeperRetreatFrom, 215f, now);
            return;
        }

        // Pre-plant behavior
        if (!_bombPlanted || bomb == null)
        {
            _holdingUseSlots.Remove(bot.Slot);

            if (_cachedCarrierSlot == bot.Slot)
            {
                // Sleeper has the C4 — let native AI plant, or gently nudge toward nearest bombsite if idle
                if (_sleeperCarriedBombSince < 0f) _sleeperCarriedBombSince = now;
                if (now - _sleeperCarriedBombSince > 12.0f && _bombSites.Count > 0)
                {
                    var site = NearestPoint(pawn.AbsOrigin, _bombSites);
                    if (site != null && Dist2D(pawn.AbsOrigin, site) > 180f)
                        SteerToward(bot, pawn, site, 210f, now);
                }
                return;
            }

            // Randomized StealAndPlant plan: hover carrier & steal bomb off their back
            if (_sleeperPlan == SleeperPlan.StealAndPlant && _cachedCarrierSlot >= 0 && _cachedCarrierSlot != bot.Slot && now >= _sleeperStealReadyAt)
            {
                var carrier = players.FirstOrDefault(p => p.Slot == _cachedCarrierSlot && SleeperEngine.IsAlive(p));
                var cp = carrier != null ? SleeperEngine.GetPawn(carrier) : null;
                if (carrier != null && cp?.AbsOrigin != null)
                {
                    float dist = Dist2D(pawn.AbsOrigin, cp.AbsOrigin);
                    if (dist <= 95f)
                    {
                        if (_sleeperStealHoverSince < 0f) _sleeperStealHoverSince = now;
                        if (now - _sleeperStealHoverSince >= 1.2f)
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
                        if (dist > 75f && dist < 1100f)
                            SteerToward(bot, pawn, cp.AbsOrigin, 215f, now);
                    }
                }
            }
            return;
        }

        // Post-plant behavior
        if (now < _sleeperNextDefuseTry)
        {
            _holdingUseSlots.Remove(bot.Slot);
            return;
        }

        var pers = GetPersonality(bot);
        float timeLeft = GetBombTimeLeft(bomb);
        bool desperate = timeLeft <= (_cfg.DefuseTime + 5.5f + pers.Caution * 4.0f);
        float safeCtRadius = 350f + pers.Caution * 200f;

        bool ctTooClose = players.Any(p =>
            p.TeamNum == 3 && SleeperEngine.IsAlive(p) &&
            SleeperEngine.GetPawn(p)?.AbsOrigin is Vector ctPos &&
            Dist2D(ctPos, bomb.AbsOrigin!) <= safeCtRadius);

        if (ctTooClose && !desperate)
        {
            _holdingUseSlots.Remove(bot.Slot);
            return;
        }

        float distToBomb = Dist2D(pawn.AbsOrigin, bomb.AbsOrigin!);
        if (distToBomb <= MathF.Max(45f, _cfg.Radius - 12f))
        {
            _sleeperScanInit = false;
            _holdingUseSlots.Add(bot.Slot);
            ScanEntrancesWhileDefusing(bot, pawn, bomb.AbsOrigin!, players, now);
        }
        else
        {
            _holdingUseSlots.Remove(bot.Slot);
            SteerToward(bot, pawn, bomb.AbsOrigin!, 215f, now);
        }
    }

    private void ScanEntrancesWhileDefusing(CCSPlayerController bot, CCSPlayerPawn pawn, Vector bombPos, List<CCSPlayerController> players, float now)
    {
        if (!_sleeperScanInit)
        {
            _sleeperScanInit = true;
            // Face roughly toward nearest CT/entrance direction as the center of our sweep
            var threat = players
                .Where(p => p.TeamNum == 3 && SleeperEngine.IsAlive(p))
                .Select(p => SleeperEngine.GetPawn(p)?.AbsOrigin)
                .Where(o => o != null)
                .OrderBy(o => Dist2D(pawn.AbsOrigin!, o!))
                .FirstOrDefault();

            _sleeperScanYawBase = threat != null
                ? YawTo(pawn.AbsOrigin!, threat)
                : GetYaw(pawn);
        }

        float sweep = MathF.Sin(now * 1.4f) * 48f;
        float yaw = NormalizeYaw(_sleeperScanYawBase + sweep);
        ZeroHorizontalVelocity(pawn, yaw);
    }

    // ---------- Decoy bot ----------

    private void TickDecoyBot(CCSPlayerController bot, CPlantedC4 bomb, List<CCSPlayerController> players, float now)
    {
        var pawn = SleeperEngine.GetPawn(bot);
        if (pawn?.AbsOrigin == null) return;

        // If marked as suspect, lie low and stay away from Ts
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
            if (closestT != null && Dist2D(pawn.AbsOrigin, closestT) < 650f)
                SteerAwayFrom(bot, pawn, closestT, 225f, now);
            return;
        }

        // Retreat/reset after lockout
        if (now < _decoyRetreatUntil && _decoyRetreatFrom != null)
        {
            _holdingUseSlots.Remove(bot.Slot);
            _decoyCurrentlyHolding = false;
            if (Dist2D(pawn.AbsOrigin, _decoyRetreatFrom) < _cfg.Radius + 140f)
                SteerAwayFrom(bot, pawn, _decoyRetreatFrom, 215f, now);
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
            IsFacing(tp, pawn.AbsOrigin, 0.65f));

        if (watchedByT && pers.Caution > 0.35f)
        {
            _holdingUseSlots.Remove(bot.Slot);
            if (_decoyCurrentlyHolding && now - _decoyHoldStartedAt >= 1.2f)
            {
                _decoyAttemptsUsed++;
                _decoyCurrentlyHolding = false;
            }
            _decoyRetreatUntil = now + 2.5f + (float)Random.Shared.NextDouble() * 3.0f;
            _decoyRetreatFrom = bomb.AbsOrigin!;
            return;
        }

        float distToBomb = Dist2D(pawn.AbsOrigin, bomb.AbsOrigin!);
        if (distToBomb <= MathF.Max(45f, _cfg.Radius - 12f))
        {
            if (!_decoyCurrentlyHolding)
            {
                _decoyCurrentlyHolding = true;
                _decoyHoldStartedAt = now;
                // Mix partial fakes with full fakes up to DecoyCap
                _decoyAttemptIsFull = Random.Shared.NextDouble() < 0.55;
                float holdDur = _decoyAttemptIsFull
                    ? _cfg.DecoyCap + 0.5f
                    : Math.Clamp(1.2f + (float)Random.Shared.NextDouble() * Math.Max(0.8f, _cfg.DecoyCap - 2.0f), 1.2f, _cfg.DecoyCap - 0.6f);
                _decoyCurrentHoldEnd = now + holdDur;
            }

            if (now >= _decoyCurrentHoldEnd && !_decoyAttemptIsFull)
            {
                // Finish partial fake and back off
                _holdingUseSlots.Remove(bot.Slot);
                _decoyCurrentlyHolding = false;
                _decoyAttemptsUsed++;
                _decoyRetreatUntil = now + 3.5f + (float)Random.Shared.NextDouble() * 4.5f;
                _decoyRetreatFrom = bomb.AbsOrigin!;
                _decoyNextTry = _decoyRetreatUntil + 1.5f + (float)Random.Shared.NextDouble() * 3.0f;
                return;
            }

            _holdingUseSlots.Add(bot.Slot);
            ZeroHorizontalVelocity(pawn, YawTo(pawn.AbsOrigin, bomb.AbsOrigin!));
        }
        else
        {
            _holdingUseSlots.Remove(bot.Slot);
            _decoyCurrentlyHolding = false;
            SteerToward(bot, pawn, bomb.AbsOrigin!, 210f, now);
        }
    }

    // ---------- Terrorist bots ----------

    private void TickTerroristBots(List<CCSPlayerController> players, CCSPlayerController mole, CCSPlayerController decoy, CPlantedC4 bomb, float now)
    {
        var aliveTs = players.Where(p => p.TeamNum == 2 && SleeperEngine.IsAlive(p)).ToList();
        var marked = _engine.MarkedSuspect;

        // Track carrier hovering every 0.25s
        if (now >= _carrierHoverCheckTime && !_bombPlanted && _cachedCarrierSlot >= 0)
        {
            _carrierHoverCheckTime = now + 0.25f;
            var carrier = aliveTs.FirstOrDefault(p => p.Slot == _cachedCarrierSlot);
            var cp = carrier != null ? SleeperEngine.GetPawn(carrier) : null;
            if (cp?.AbsOrigin != null)
            {
                foreach (var t in aliveTs.Where(p => p.Slot != _cachedCarrierSlot))
                {
                    var tp = SleeperEngine.GetPawn(t);
                    if (tp?.AbsOrigin == null) continue;
                    if (Dist2D(tp.AbsOrigin, cp.AbsOrigin) <= 170f)
                    {
                        foreach (var obs in aliveTs.Where(p => p.IsBot && p.Slot != t.Slot))
                        {
                            var op = SleeperEngine.GetPawn(obs);
                            if (op?.AbsOrigin == null || Dist2D(op.AbsOrigin, tp.AbsOrigin) > 600f) continue;
                            var om = GetMemory(obs.Slot);
                            om.CarrierHoverTime.TryGetValue(t.Slot, out float ht);
                            om.CarrierHoverTime[t.Slot] = ht + 0.25f;
                        }
                    }
                }
            }
        }

        // Team-wide !jam decision check
        if (now >= _nextTeamJamAllowedCheck && now >= _engine.JamCooldownUntil && now >= _engine.JamUntil)
        {
            _nextTeamJamAllowedCheck = now + 2.5f + (float)Random.Shared.NextDouble() * 3.0f;
            TryTerroristBotJam(aliveTs, mole, bomb, players, now);
        }

        foreach (var bot in aliveTs.Where(p => p.IsBot))
        {
            bool isSleeper = mole != null && bot.Slot == mole.Slot;
            bool isDecoy = decoy != null && bot.Slot == decoy.Slot;
            var mem = GetMemory(bot.Slot);
            var pers = GetPersonality(bot);
            var pawn = SleeperEngine.GetPawn(bot);
            if (pawn?.AbsOrigin == null) continue;

            // Active hunt steering toward marked suspect (for loyal Ts & Decoy, not self)
            if (marked != null && marked.Slot != bot.Slot && SleeperEngine.IsAlive(marked) && !isSleeper)
            {
                var mp = SleeperEngine.GetPawn(marked);
                if (mp?.AbsOrigin != null && Dist2D(pawn.AbsOrigin, mp.AbsOrigin) > 130f)
                    SteerToward(bot, pawn, mp.AbsOrigin, 220f, now);
            }

            // Close-range glove & hover observation (staggered per bot)
            if (!isSleeper && now >= mem.NextGloveCheckTime)
            {
                mem.NextGloveCheckTime = now + 1.5f;

                if (mole != null && mole.Slot != bot.Slot && SleeperEngine.IsAlive(mole))
                {
                    var mp = SleeperEngine.GetPawn(mole);
                    if (mp?.AbsOrigin != null && Dist2D(pawn.AbsOrigin, mp.AbsOrigin) <= 270f && IsFacing(pawn, mp.AbsOrigin, 0.55f))
                    {
                        if (Random.Shared.NextDouble() < 0.22 + pers.Attention * 0.30)
                        {
                            AddSuspicion(mem, mole.Slot, 80f);
                            if (!mem.CalledOutGloves && Random.Shared.NextDouble() < pers.Chattiness)
                            {
                                mem.CalledOutGloves = true;
                                var name = ShortName(mole.PlayerName);
                                ScheduleTeamChat(bot, 0.4f, 1.3f, $"yo {name} has the red gloves");
                            }
                        }
                    }
                }

                // Suspicion from repeated carrier hovering
                foreach (var kv in mem.CarrierHoverTime.ToList())
                {
                    if (kv.Value >= 4.0f && !mem.ClearedDecoys.Contains(kv.Key))
                    {
                        mem.CarrierHoverTime[kv.Key] = 0f;
                        AddSuspicion(mem, kv.Key, 20f + pers.Paranoia * 15f);
                        var hovered = FindPlayerBySlot(kv.Key);
                        if (hovered != null && !mem.CalledOutHover && Random.Shared.NextDouble() < pers.Chattiness * 0.5f)
                        {
                            mem.CalledOutHover = true;
                            ScheduleTeamChat(bot, 0.4f, 1.4f, $"why is {ShortName(hovered.PlayerName)} hovering the bomb");
                        }
                    }
                }
            }

            // Suspect voting (includes Sleeper following crowd)
            if (now >= mem.NextVoteCheckTime && aliveTs.Count >= 2)
            {
                mem.NextVoteCheckTime = now + 5.5f + (float)Random.Shared.NextDouble() * 6.5f;
                TryTerroristBotVote(bot, mem, pers, aliveTs, mole, decoy, isSleeper);
            }
        }
    }

    private void TryTerroristBotJam(List<CCSPlayerController> aliveTs, CCSPlayerController mole, CPlantedC4 bomb, List<CCSPlayerController> players, float now)
    {
        var eligible = aliveTs.Where(p => p.IsBot && (mole == null || p.Slot != mole.Slot)).ToList();
        if (eligible.Count == 0) return;

        bool earlyWindow = _rolesAssignedTime > 0f && now - _rolesAssignedTime >= 6f && now - _rolesAssignedTime <= 20f;
        bool freshDrone = _lastDroneReadoutForT > 0f && now - _lastDroneReadoutForT <= 4.5f;
        bool sleeperDefusing = _engine.IsMoleDefusing;
        bool ctPressingSite = bomb?.AbsOrigin != null && players.Any(p =>
            p.TeamNum == 3 && SleeperEngine.IsAlive(p) &&
            SleeperEngine.GetPawn(p)?.AbsOrigin is Vector cp &&
            Dist2D(cp, bomb.AbsOrigin) <= 560f);

        bool shouldJam = freshDrone || sleeperDefusing || ctPressingSite || (earlyWindow && Random.Shared.NextDouble() < 0.35);
        if (!shouldJam) return;

        var bot = eligible[Random.Shared.Next(eligible.Count)];
        var pers = GetPersonality(bot);
        string msg = freshDrone ? "jamming before they drone again" :
                     ctPressingSite ? "cts pushing site, jamming" :
                     "!jam";

        SayTeamThenAction(bot, msg, 0.35f, 0.9f, () =>
        {
            if (!_engine.IsRoundLive || !SleeperEngine.IsAlive(bot) || bot.TeamNum != 2) return;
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
        bool isSleeper)
    {
        float threshold = 45f + (1f - pers.Paranoia) * 35f;
        bool existingVoteExists = _engine.SuspectVotes.Values.Any(s => aliveTs.Any(t => t.Slot == s && t.Slot != bot.Slot));
        float topSusp = mem.Suspicion.Where(kv => kv.Key != bot.Slot && !mem.ClearedDecoys.Contains(kv.Key)).Select(kv => kv.Value).DefaultIfEmpty(0f).Max();

        // Sleeper mostly follows existing crowd votes to blend in
        if (isSleeper)
        {
            if (!existingVoteExists) return;
            if (Random.Shared.NextDouble() > 0.80) return;
        }
        else
        {
            if (topSusp < threshold && !existingVoteExists) return;
            if (mem.HasVoted && topSusp < threshold + 20f && Random.Shared.NextDouble() > 0.25) return;
        }

        CCSPlayerController target = PickTerroristVoteTarget(bot, mem, aliveTs, mole, decoy, existingVoteExists);
        if (target == null || target.Slot == bot.Slot || target.Slot == mem.LastVotedSlot) return;

        mem.HasVoted = true;
        mem.LastVotedSlot = target.Slot;
        string query = GetUniqueNameQuery(target, aliveTs);

        string chatLine = Random.Shared.Next(3) switch
        {
            0 => $"!suspect {query.ToLowerInvariant()}",
            1 => $"voting {query.ToLowerInvariant()}",
            _ => $"!suspect {query.ToLowerInvariant()} feels sus"
        };

        SayTeamThenAction(bot, chatLine, 0.45f, 1.15f, () =>
        {
            if (!_engine.IsRoundLive || !SleeperEngine.IsAlive(bot) || bot.TeamNum != 2) return;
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

        // 70% converge onto the leading existing vote so a majority actually forms
        if (existingVoteExists && Random.Shared.NextDouble() < 0.70)
        {
            var topSlot = _engine.SuspectVotes
                .Where(kv => candidates.Any(c => c.Slot == kv.Value))
                .GroupBy(kv => kv.Value)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault(-1);

            var picked = candidates.FirstOrDefault(c => c.Slot == topSlot);
            if (picked != null) return picked;
        }

        // Otherwise lean 55% Sleeper / 30% Decoy / 15% random
        double roll = Random.Shared.NextDouble();
        if (roll < 0.55 && mole != null && mole.Slot != bot.Slot && candidates.Any(c => c.Slot == mole.Slot))
            return mole;

        if (roll < 0.85 && decoy != null && decoy.Slot != bot.Slot && !mem.ClearedDecoys.Contains(decoy.Slot) && candidates.Any(c => c.Slot == decoy.Slot))
            return decoy;

        var nonCleared = candidates.Where(c => !mem.ClearedDecoys.Contains(c.Slot)).ToList();
        if (nonCleared.Count > 0)
            return nonCleared[Random.Shared.Next(nonCleared.Count)];

        return candidates[Random.Shared.Next(candidates.Count)];
    }

    private void TickMarkedSuspectCombat(List<CCSPlayerController> players, float now)
    {
        var marked = _engine.MarkedSuspect;
        if (marked == null || !marked.IsValid || !SleeperEngine.IsAlive(marked) || marked.TeamNum != 2) return;
        var mp = SleeperEngine.GetPawn(marked);
        if (mp?.AbsOrigin == null) return;

        var mole = _engine.Mole;

        foreach (var bot in players.Where(p => p.IsBot && p.TeamNum == 2 && p.Slot != marked.Slot && SleeperEngine.IsAlive(p)))
        {
            // Sleeper holds off executing marked suspect unless it's convenient/safe, or plays half-heartedly
            if (mole != null && bot.Slot == mole.Slot) continue;

            var bp = SleeperEngine.GetPawn(bot);
            if (bp?.AbsOrigin == null) continue;

            float dist = Dist2D(bp.AbsOrigin, mp.AbsOrigin);
            float dz = MathF.Abs(bp.AbsOrigin.Z - mp.AbsOrigin.Z);
            if (dist > 680f || dz > 85f)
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

            // Aim at suspect
            float yaw = YawTo(bp.AbsOrigin, mp.AbsOrigin);
            ZeroOrKeepVelocityWithYaw(bp, yaw);

            // Weapon cadence + hit probability by distance
            mem.NextAttackTime = now + 0.16f + (float)Random.Shared.NextDouble() * 0.18f;
            float hitChance = Math.Clamp(0.75f - (dist / 1200f), 0.25f, 0.72f);
            try { bp.EmitSound("Weapon_AK47.Single"); } catch { }

            if (Random.Shared.NextDouble() <= hitChance && mp.Health > 0)
            {
                int dmg = Math.Clamp((int)MathF.Round(16f + (float)Random.Shared.NextDouble() * 14f), 12, 34);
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

    private void ScheduleCtIntelRun()
    {
        if (_ctIntelPulledOnce || _ctIntelInFlight) return;
        var cts = GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 3 && SleeperEngine.IsAlive(p)).ToList();
        if (cts.Count == 0) return;

        var chosen = cts[Random.Shared.Next(cts.Count)];
        float delay = 1.5f + (float)Random.Shared.NextDouble() * 4.0f; // 1.5s - 5.5s
        int gen = _roundGen;
        int botSlot = chosen.Slot;
        _ctIntelInFlight = true;

        _host.AddTimer(delay, () =>
        {
            if (gen != _roundGen || !_engine.IsRoundLive) return;
            var bot = FindPlayerBySlot(botSlot);
            if (bot == null || !bot.IsValid || !SleeperEngine.IsAlive(bot) || bot.TeamNum != 3)
            {
                _ctIntelInFlight = false;
                ScheduleCtIntelRun();
                return;
            }

            SayTeamThenAction(bot, "!intel", 0.35f, 0.85f, () =>
            {
                _ctIntelInFlight = false;
                if (gen != _roundGen || !_engine.IsRoundLive || !SleeperEngine.IsAlive(bot) || bot.TeamNum != 3) return;

                if (_engine.BotExecuteIntel(bot, out bool jammed, out var suspects))
                {
                    if (jammed)
                    {
                        ScheduleTeamChat(bot, 0.4f, 1.1f, "signal jammed cant check intel");
                        // Retry after jam expires
                        _host.AddTimer(10.5f + (float)Random.Shared.NextDouble() * 2.0f, () =>
                        {
                            if (gen == _roundGen && _engine.IsRoundLive && !_ctIntelPulledOnce)
                                ScheduleCtIntelRun();
                        });
                        return;
                    }

                    _ctIntelPulledOnce = true;
                    if (suspects.Count == 2)
                    {
                        string msg = Random.Shared.Next(2) == 0
                            ? $"intel says {suspects[0]} or {suspects[1]}"
                            : $"suspects r {suspects[0]} and {suspects[1]}";
                        ScheduleTeamChat(bot, 0.5f, 1.4f, msg);
                        AdoptIntelForCtBots(suspects, 0.8f, 2.2f);
                    }
                    else if (suspects.Count == 0)
                    {
                        ScheduleTeamChat(bot, 0.5f, 1.2f, "no sleeper this round");
                    }
                }
            });
        });
    }

    private void TickCtBots(List<CCSPlayerController> players, CCSPlayerController mole, CCSPlayerController decoy, CPlantedC4 bomb, float delta, float now)
    {
        var aliveCts = players.Where(p => p.TeamNum == 3 && SleeperEngine.IsAlive(p)).ToList();
        if (aliveCts.Count == 0) return;

        // Post-plant !drone on loose timer obeying shared 30s cooldown
        if (_bombPlanted && bomb != null && !_ctDroneInFlight && now >= _ctNextDroneTry && now >= _engine.DroneCooldownUntil)
        {
            var droneBots = aliveCts.Where(p => p.IsBot).ToList();
            if (droneBots.Count > 0)
            {
                var chosen = droneBots[Random.Shared.Next(droneBots.Count)];
                _ctDroneInFlight = true;
                _ctNextDroneTry = now + 8.0f + (float)Random.Shared.NextDouble() * 8.0f;

                int gen = _roundGen;
                SayTeamThenAction(chosen, Random.Shared.Next(2) == 0 ? "!drone" : "running drone", 0.35f, 0.9f, () =>
                {
                    _ctDroneInFlight = false;
                    if (gen != _roundGen || !_engine.IsRoundLive || !SleeperEngine.IsAlive(chosen) || chosen.TeamNum != 3) return;

                    _engine.BotExecuteDrone(chosen, out bool jammed, out bool onCooldown, out bool deceased, out string place);
                    if (onCooldown) return;
                    if (jammed)
                    {
                        ScheduleTeamChat(chosen, 0.4f, 1.2f, "comms jammed wasted drone");
                        return;
                    }

                    BroadcastDroneIntelToCtBots(chosen, deceased, place, announceInChat: true);
                });
            }
        }

        // Per-CT observation (glove checks 25% per 1.5s once each, plain hands clearing, drone cross-reference)
        foreach (var bot in aliveCts.Where(p => p.IsBot))
        {
            var mem = GetMemory(bot.Slot);
            var pers = GetPersonality(bot);
            var bp = SleeperEngine.GetPawn(bot);
            if (bp?.AbsOrigin == null) continue;

            if (now >= mem.NextGloveCheckTime)
            {
                mem.NextGloveCheckTime = now + 1.5f;

                // Check red gloves on Sleeper (25% per 1.5s check, once each)
                if (mole != null && SleeperEngine.IsAlive(mole) && !mem.CheckedGloveSlots.Contains(mole.Slot))
                {
                    var mp = SleeperEngine.GetPawn(mole);
                    if (mp?.AbsOrigin != null && Dist2D(bp.AbsOrigin, mp.AbsOrigin) <= 280f && IsFacing(bp, mp.AbsOrigin, 0.55f))
                    {
                        if (Random.Shared.NextDouble() < 0.25)
                        {
                            mem.CheckedGloveSlots.Add(mole.Slot);
                            IdentifySleeperForCtBot(bot, mem, mole, "red gloves");
                        }
                    }
                }

                // Check plain hands on non-Sleeper intel suspects -> clears them, proving the other is Sleeper
                foreach (var susSlot in mem.IntelSuspectSlots.ToList())
                {
                    if (mole != null && susSlot == mole.Slot) continue;
                    if (mem.CheckedGloveSlots.Contains(susSlot)) continue;

                    var sus = players.FirstOrDefault(p => p.Slot == susSlot && SleeperEngine.IsAlive(p));
                    var sp = sus != null ? SleeperEngine.GetPawn(sus) : null;
                    if (sus != null && sp?.AbsOrigin != null && Dist2D(bp.AbsOrigin, sp.AbsOrigin) <= 280f && IsFacing(bp, sp.AbsOrigin, 0.55f))
                    {
                        if (Random.Shared.NextDouble() < 0.25)
                        {
                            mem.CheckedGloveSlots.Add(susSlot);
                            mem.ClearedPlainSlots.Add(susSlot);

                            var otherSlot = mem.IntelSuspectSlots.FirstOrDefault(s => s != susSlot);
                            if (otherSlot >= 0 && otherSlot != susSlot)
                                mem.BelievedSleeperSlot = otherSlot;

                            if (!mem.CalledOutPlainHands)
                            {
                                mem.CalledOutPlainHands = true;
                                var other = FindPlayerBySlot(otherSlot);
                                string line = other != null
                                    ? $"{ShortName(sus.PlayerName)} has plain hands so its {ShortName(other.PlayerName)}"
                                    : $"{ShortName(sus.PlayerName)} has plain hands";
                                ScheduleTeamChat(bot, 0.5f, 1.3f, line);
                                AdoptClearForCtBots(susSlot, otherSlot);
                            }
                        }
                    }
                }

                // Cross-reference drone location with visible intel suspects
                if (mem.KnowsIntel && mem.IntelSuspectSlots.Count == 2 && !string.IsNullOrEmpty(mem.KnownDronePlace) && !mem.SleeperKnownDead)
                {
                    var s0 = players.FirstOrDefault(p => p.Slot == mem.IntelSuspectSlots[0] && SleeperEngine.IsAlive(p));
                    var s1 = players.FirstOrDefault(p => p.Slot == mem.IntelSuspectSlots[1] && SleeperEngine.IsAlive(p));
                    var p0 = s0 != null ? SleeperEngine.GetPawn(s0) : null;
                    var p1 = s1 != null ? SleeperEngine.GetPawn(s1) : null;

                    if (p0?.AbsOrigin != null && p1?.AbsOrigin != null)
                    {
                        string place0 = SleeperEngine.CleanPlaceName(p0.LastPlaceName);
                        string place1 = SleeperEngine.CleanPlaceName(p1.LastPlaceName);
                        bool match0 = place0.Equals(mem.KnownDronePlace, StringComparison.OrdinalIgnoreCase);
                        bool match1 = place1.Equals(mem.KnownDronePlace, StringComparison.OrdinalIgnoreCase);

                        if (match0 && !match1 && Dist2D(bp.AbsOrigin, p1.AbsOrigin) <= 750f)
                        {
                            mem.ClearedPlainSlots.Add(s1.Slot);
                            mem.BelievedSleeperSlot = s0.Slot;
                        }
                        else if (match1 && !match0 && Dist2D(bp.AbsOrigin, p0.AbsOrigin) <= 750f)
                        {
                            mem.ClearedPlainSlots.Add(s0.Slot);
                            mem.BelievedSleeperSlot = s1.Slot;
                        }
                    }
                }
            }
        }

        // Guard defuser / take over defusing if Sleeper dead or time running low
        TickCtDefuseAndGuard(aliveCts, bomb, delta, now);
    }

    private void TickCtDefuseAndGuard(List<CCSPlayerController> aliveCts, CPlantedC4 bomb, float delta, float now)
    {
        if (!_bombPlanted || bomb?.AbsOrigin == null)
        {
            CancelCtTakeoverDefuse();
            return;
        }

        // If a trusted Sleeper/Decoy is actively defusing, guard them instead of interrupting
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
                foreach (var ct in aliveCts.Where(p => p.IsBot))
                {
                    var cp = SleeperEngine.GetPawn(ct);
                    if (cp?.AbsOrigin == null) continue;
                    float d = Dist2D(cp.AbsOrigin, bombPos);
                    if (d > 380f && d < 950f)
                        SteerToward(ct, cp, bombPos, 210f, now);
                }
                return;
            }
        }

        // Determine if CT bots should take over defusing
        bool knowSleeperDead = _sharedDroneDeceased || aliveCts.Any(p => p.IsBot && GetMemory(p.Slot).SleeperKnownDead);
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

        // Pick closest alive CT bot as designated defuser
        var ctBots = aliveCts.Where(p => p.IsBot).ToList();
        if (ctBots.Count == 0) { CancelCtTakeoverDefuse(); return; }

        var chosen = ctBots.FirstOrDefault(p => p.Slot == _ctTakeoverDefuserSlot)
                     ?? ctBots.OrderBy(p => Dist2D(SleeperEngine.GetPawn(p)?.AbsOrigin ?? bombPos, bombPos)).First();

        _ctTakeoverDefuserSlot = chosen.Slot;
        var pawn = SleeperEngine.GetPawn(chosen);
        if (pawn?.AbsOrigin == null) { CancelCtTakeoverDefuse(); return; }

        float dist = Dist2D(pawn.AbsOrigin, bombPos);
        if (dist <= 65f)
        {
            float needed = HasDefuserKit(chosen) ? 5.0f : 10.0f;
            if (!_ctTakeoverBarActive)
            {
                _ctTakeoverBarActive = true;
                _ctTakeoverProgress = 0f;
                _ctTakeoverStartTime = now;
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
            SteerToward(chosen, pawn, bombPos, 225f, now);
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

    private void IdentifySleeperForCtBot(CCSPlayerController bot, BotMemory mem, CCSPlayerController mole, string reason)
    {
        mem.BelievedSleeperSlot = mole.Slot;
        foreach (var s in mem.IntelSuspectSlots.Where(s => s != mole.Slot))
            mem.ClearedPlainSlots.Add(s);

        if (!mem.CalledOutGlovesCt)
        {
            mem.CalledOutGlovesCt = true;
            var msg = reason == "red gloves"
                ? $"yo {ShortName(mole.PlayerName)} has red gloves"
                : $"{ShortName(mole.PlayerName)} is the sleeper";
            ScheduleTeamChat(bot, 0.45f, 1.25f, msg);
            AdoptGloveSightingForCtBots(mole.Slot);
        }
    }

    private void AdoptIntelForCtBots(IReadOnlyList<string> suspectNames, float delayMin, float delayMax)
    {
        if (suspectNames == null || suspectNames.Count == 0) return;
        int gen = _roundGen;
        var namesCopy = suspectNames.ToList();

        foreach (var ct in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 3))
        {
            float d = delayMin + (float)Random.Shared.NextDouble() * (delayMax - delayMin);
            int slot = ct.Slot;
            _host.AddTimer(d, () =>
            {
                if (gen != _roundGen || !_engine.IsRoundLive) return;
                var mem = GetMemory(slot);
                mem.KnowsIntel = true;
                mem.IntelSuspectSlots.Clear();
                foreach (var n in namesCopy)
                {
                    var match = GetValidPlayers().FirstOrDefault(p => p.PlayerName.Equals(n, StringComparison.OrdinalIgnoreCase));
                    if (match != null) mem.IntelSuspectSlots.Add(match.Slot);
                }
            });
        }
    }

    private void AdoptGloveSightingForCtBots(int sleeperSlot)
    {
        int gen = _roundGen;
        foreach (var ct in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 3))
        {
            int slot = ct.Slot;
            _host.AddTimer(0.8f + (float)Random.Shared.NextDouble() * 1.4f, () =>
            {
                if (gen != _roundGen || !_engine.IsRoundLive) return;
                var mem = GetMemory(slot);
                mem.BelievedSleeperSlot = sleeperSlot;
                foreach (var s in mem.IntelSuspectSlots.Where(s => s != sleeperSlot))
                    mem.ClearedPlainSlots.Add(s);
            });
        }
    }

    private void AdoptClearForCtBots(int clearedSlot, int otherSlot)
    {
        int gen = _roundGen;
        foreach (var ct in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 3))
        {
            int slot = ct.Slot;
            _host.AddTimer(0.8f + (float)Random.Shared.NextDouble() * 1.4f, () =>
            {
                if (gen != _roundGen || !_engine.IsRoundLive) return;
                var mem = GetMemory(slot);
                mem.ClearedPlainSlots.Add(clearedSlot);
                if (otherSlot >= 0 && otherSlot != clearedSlot && mem.BelievedSleeperSlot < 0)
                    mem.BelievedSleeperSlot = otherSlot;
            });
        }
    }

    private void BroadcastDroneIntelToCtBots(CCSPlayerController reporter, bool deceased, string place, bool announceInChat)
    {
        _sharedDroneDeceased = deceased;
        _sharedDronePlace = place;
        _sharedDroneTime = Server.CurrentTime;

        if (announceInChat && reporter != null && reporter.IsBot)
        {
            string msg = deceased
                ? "drone says sleeper is dead"
                : $"drone says sleeper near {place.ToLowerInvariant()}";
            ScheduleTeamChat(reporter, 0.5f, 1.3f, msg);
        }

        int gen = _roundGen;
        foreach (var ct in GetValidPlayers().Where(p => p.IsBot && p.TeamNum == 3))
        {
            int slot = ct.Slot;
            _host.AddTimer(0.8f + (float)Random.Shared.NextDouble() * 1.4f, () =>
            {
                if (gen != _roundGen || !_engine.IsRoundLive) return;
                var mem = GetMemory(slot);
                mem.KnownDronePlace = place;
                mem.KnownDroneTime = Server.CurrentTime;
                if (deceased)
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
                // Check if bot is aiming near any protected T suspect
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
                    if (diff > 22f) continue;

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
                    LockBotFire(bot, 10);
            }
            else if (mole != null && bot.Slot == mole.Slot)
            {
                // Sleeper holds fire on CTs unless pushed into self-defense
                foreach (var ct in players.Where(p => p.TeamNum == 3 && SleeperEngine.IsAlive(p)))
                {
                    var cp = SleeperEngine.GetPawn(ct);
                    if (cp?.AbsOrigin == null) continue;
                    float dist = Dist2D(bp.AbsOrigin, cp.AbsOrigin);
                    if (dist > 1200f || MathF.Abs(bp.AbsOrigin.Z - cp.AbsOrigin.Z) > 180f) continue;

                    float diff = MathF.Abs(NormalizeYaw(YawTo(bp.AbsOrigin, cp.AbsOrigin) - GetYaw(bp)));
                    if (diff <= 24f && !IsSleeperSelfDefenseAllowed(bot, ct.Slot))
                    {
                        LockBotFire(bot, 10);
                        break;
                    }
                }
            }
        }
    }

    private bool ShouldCtBotProtect(CCSPlayerController ctBot, CCSPlayerController tTarget)
    {
        if (_damagedCtSlots.Contains(tTarget.Slot)) return false;
        var mem = GetMemory(ctBot.Slot);
        if (mem.BelievedSleeperSlot == tTarget.Slot) return true;
        if (mem.HoldsFireOnBothSuspects && mem.IntelSuspectSlots.Contains(tTarget.Slot) && !mem.ClearedPlainSlots.Contains(tTarget.Slot))
            return true;
        return false;
    }

    private bool IsSleeperSelfDefenseAllowed(CCSPlayerController sleeperBot, int ctSlot)
    {
        if (_sleeperSelfDefenseUntil.TryGetValue(ctSlot, out float until) && Server.CurrentTime < until)
            return true;
        var sp = SleeperEngine.GetPawn(sleeperBot);
        if (sp != null && sp.Health < 45) return true;
        return false;
    }

    private static void LockBotFire(CCSPlayerController bot, int ticks)
    {
        var pawn = SleeperEngine.GetPawn(bot);
        var weapon = pawn?.WeaponServices?.ActiveWeapon?.Value;
        if (weapon == null || !weapon.IsValid) return;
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

    // ---------- team chat helpers ----------

    private void SayTeam(CCSPlayerController bot, string message)
    {
        if (bot == null || !bot.IsValid || string.IsNullOrWhiteSpace(message)) return;
        string tag = bot.TeamNum == 2 ? $"{Orange}(Terrorist){Default}" : $"{LightBlue}(Counter-Terrorist){Default}";
        string line = $" {tag} {bot.PlayerName}: {message}";

        foreach (var p in GetValidPlayers().Where(x => x.TeamNum == bot.TeamNum && !x.IsBot))
            p.PrintToChat(line);
    }

    private void ScheduleTeamChat(CCSPlayerController bot, float minDelay, float maxDelay, string message)
    {
        int gen = _roundGen;
        int slot = bot.Slot;
        float delay = minDelay + (float)Random.Shared.NextDouble() * (maxDelay - minDelay);
        _host.AddTimer(delay, () =>
        {
            if (gen != _roundGen || !_engine.IsRoundLive) return;
            var b = FindPlayerBySlot(slot);
            if (b == null || !b.IsValid || !SleeperEngine.IsAlive(b)) return;
            SayTeam(b, message);
        });
    }

    private void SayTeamThenAction(CCSPlayerController bot, string message, float minExecDelay, float maxExecDelay, Action action)
    {
        SayTeam(bot, message);
        int gen = _roundGen;
        float delay = minExecDelay + (float)Random.Shared.NextDouble() * (maxExecDelay - minExecDelay);
        _host.AddTimer(delay, () =>
        {
            if (gen != _roundGen || !_engine.IsRoundLive) return;
            action?.Invoke();
        });
    }

    // ---------- steering & geometry ----------

    private void SteerToward(CCSPlayerController bot, CCSPlayerPawn pawn, Vector goal, float speed, float now)
    {
        if (pawn?.AbsOrigin == null || goal == null) return;
        float yaw = YawTo(pawn.AbsOrigin, goal);

        // Simple stuck sidestepping so bots slide around corners instead of freezing on walls
        if (!_stuck.TryGetValue(bot.Slot, out var st))
        {
            st = new StuckState { LastPos = pawn.AbsOrigin, LastCheckTime = now };
            _stuck[bot.Slot] = st;
        }

        if (now - st.LastCheckTime >= 0.55f)
        {
            float moved = Dist2D(pawn.AbsOrigin, st.LastPos);
            st.LastPos = new Vector(pawn.AbsOrigin.X, pawn.AbsOrigin.Y, pawn.AbsOrigin.Z);
            st.LastCheckTime = now;

            if (moved < 14f)
            {
                if (st.StuckSince < 0f) st.StuckSince = now;
                st.SidestepUntil = now + 0.85f;
                st.SidestepSign = Random.Shared.Next(2) == 0 ? 1f : -1f;
            }
            else
            {
                st.StuckSince = -1f;
            }
        }

        // If stuck > 3.5s, yield briefly to CS2 native navmesh AI
        if (st.StuckSince > 0f && now - st.StuckSince > 3.5f)
        {
            if (now - st.StuckSince > 5.0f) st.StuckSince = -1f;
            return;
        }

        float moveYaw = now < st.SidestepUntil ? NormalizeYaw(yaw + st.SidestepSign * 85f) : yaw;
        ApplyVelocityYaw(pawn, moveYaw, yaw, speed);
    }

    private void SteerAwayFrom(CCSPlayerController bot, CCSPlayerPawn pawn, Vector danger, float speed, float now)
    {
        if (pawn?.AbsOrigin == null || danger == null) return;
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
        try
        {
            pawn.Teleport(null, new QAngle(0f, lookYaw, 0f), null);
        }
        catch { }
    }

    // ---------- caches & helpers ----------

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
                    _lastKnownCarrierSlot = t.Slot;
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
                ReactionTime = 0.25f + (float)Random.Shared.NextDouble() * 0.60f,
                Chattiness = 0.15f + (float)Random.Shared.NextDouble() * 0.80f,
                Paranoia = 0.20f + (float)Random.Shared.NextDouble() * 0.75f,
                Caution = 0.20f + (float)Random.Shared.NextDouble() * 0.75f,
                Attention = 0.25f + (float)Random.Shared.NextDouble() * 0.70f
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

    private static Vector NearestPoint(Vector origin, List<Vector> pts)
    {
        Vector best = null;
        float bestD = float.MaxValue;
        foreach (var pt in pts)
        {
            float d = Dist2D(origin, pt);
            if (d < bestD) { bestD = d; best = pt; }
        }
        return best;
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
