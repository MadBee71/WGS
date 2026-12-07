namespace WGS.Games;

public class ETS2Plugin : ScsTruckPluginBase
{
    public override string GameId        => "ets2";
    public override string GameName      => "Euro Truck Simulator 2";
    public override string Description   => "Multiplayer trucking convoy server — needs server packages exported from the game";
    public override string Category      => "Simulation";
    // The dedicated server installs with an anonymous SteamCMD login (checked); it used to ask for a Steam login.
    public override int    SteamAppId    => 1948160;
    public override int    WorkshopAppId   => 227300;
    public override int    GameStoreAppId => 227300;
    public override string Executable    => @"bin\win_x64\eurotrucks2_server.exe";
    protected override string HomeFolderName => "Euro Truck Simulator 2";
}
