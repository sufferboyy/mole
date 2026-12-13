using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sleeper;

public enum SleeperMode { Standard, Infected }

public class SleeperConfig
{
    [JsonPropertyName("mode")] public string Mode { get; set; } = "standard";

    [JsonPropertyName("defuse_time_seconds")] public float DefuseTime { get; set; } = 10f;
    [JsonPropertyName("defuse_time_with_kit_seconds")] public float DefuseTimeWithKit { get; set; } = 5f;
    [JsonPropertyName("defuse_radius")] public float Radius { get; set; } = 70f;
    [JsonPropertyName("reveal_delay_after_freeze")] public float RevealDelay { get; set; } = 1f;
    [JsonPropertyName("mole_reward")] public int MoleReward { get; set; } = 3000;
    [JsonPropertyName("ct_helper_reward")] public int CtHelperReward { get; set; } = 500;
    [JsonPropertyName("mole_fail_penalty")] public int MoleFailPenalty { get; set; } = 1000;
    [JsonPropertyName("hunter_reward")] public int HunterReward { get; set; } = 500;
    [JsonPropertyName("no_mole_chance")] public float NoMoleChance { get; set; } = 0.1f;
    [JsonPropertyName("give_mole_defuse_kit")] public bool GiveKit { get; set; } = true;
    [JsonPropertyName("allow_bots_as_mole")] public bool AllowBots { get; set; } = false;

    [JsonPropertyName("mole_persists_on_survive")] public bool Persist { get; set; } = true;
    [JsonPropertyName("max_persist_streak")] public int MaxStreak { get; set; } = 5;

    [JsonPropertyName("reveal_to_spectators")] public bool RevealToSpectators { get; set; } = true;
    [JsonPropertyName("reveal_cam")] public bool RevealCam { get; set; } = true;
    [JsonPropertyName("reveal_cam_duration")] public float RevealCamDuration { get; set; } = 4f;

    [JsonPropertyName("mole_gloves")] public string MoleGloves { get; set; } = "studded_bloodhound_gloves";
    [JsonPropertyName("mole_knife")] public string MoleKnife { get; set; } = "weapon_knife_karambit";

    [JsonPropertyName("decoy_enabled")] public bool DecoyEnabled { get; set; } = true;
    [JsonPropertyName("decoy_chance")] public float DecoyChance { get; set; } = 1.0f;
    [JsonPropertyName("decoy_cap_seconds")] public float DecoyCap { get; set; } = 10f;

    [JsonPropertyName("infection_enabled")] public bool InfectionEnabled { get; set; } = false;
    [JsonPropertyName("max_infections_per_round")] public int MaxInfections { get; set; } = 3;

    [JsonPropertyName("intel_enabled")] public bool IntelEnabled { get; set; } = false;
    [JsonPropertyName("intel_delay")] public float IntelDelay { get; set; } = 15f;

    [JsonPropertyName("leaderboard_on_round_end")] public bool Leaderboard { get; set; } = true;

    public static SleeperConfig Default() => new();

    public void ApplyModePreset(SleeperMode mode)
    {
        if (mode == SleeperMode.Infected)
        {
            Mode = "infected";
            InfectionEnabled = true;
            IntelEnabled = true;
            DefuseTime = 12f;
            NoMoleChance = 0.05f;
            MoleFailPenalty = 750;
        }
        else
        {
            Mode = "standard";
            InfectionEnabled = false;
            IntelEnabled = false;
            DefuseTime = 10f;
            NoMoleChance = 0.1f;
            MoleFailPenalty = 1000;
        }
    }

    public static SleeperConfig Load(string dir)
    {
        var path = Path.Combine(dir, "config.json");
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<SleeperConfig>(File.ReadAllText(path)) ?? Default();
            var fresh = Default();
            Save(dir, fresh);
            return fresh;
        }
        catch { return Default(); }
    }

    public static void Save(string dir, SleeperConfig cfg)
    {
        try
        {
            File.WriteAllText(Path.Combine(dir, "config.json"),
                JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}

public class MoleStats
{
    public string Name = "";
    public int Defuses;
    public int Kills;
    public int Deaths;
    public int Score => Defuses * 3 + Kills - Deaths;
}
