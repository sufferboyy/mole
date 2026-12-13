using CounterStrikeSharp.API.Core;

namespace Sleeper;

public class SleeperPlugin : BasePlugin
{
    public override string ModuleName => "Sleeper";
    public override string ModuleVersion =>
        typeof(SleeperPlugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    public override string ModuleAuthor => "Venice";
    public override string ModuleDescription => "Secret mole gamemode with switchable rulesets.";

    private SleeperEngine _engine;

    public override void Load(bool hotReload)
    {
        _engine = new SleeperEngine(this);
        _engine.Load();
        RegisterListener<Listeners.OnTick>(_engine.OnTick);
    }

    
}
