namespace WGS.Games;

public class AmericanTruckSimulatorPlugin : ScsTruckPluginBase
{
    public override string GameId          => "ats";
    public override string GameName        => "American Truck Simulator";
    public override string Description     => "Convoy trucking server across the USA — needs server packages exported from the game";
    public override string Category        => "Simulation";
    public override int    SteamAppId      => 2239530;
    public override int    WorkshopAppId   => 2239530;
    public override int    GameStoreAppId  => 270880;
    public override string Executable      => @"bin\win_x64\amtrucks_server.exe";
    protected override string HomeFolderName => "American Truck Simulator";
}
