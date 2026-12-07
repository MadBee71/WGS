namespace WGS.Models;

public class CustomGameDefinition
{
    public string GameId            { get; set; } = string.Empty;
    public string GameName          { get; set; } = string.Empty;
    public string Description       { get; set; } = string.Empty;
    public string Category          { get; set; } = string.Empty;
    public string Executable        { get; set; } = string.Empty;
    public int    SteamAppId        { get; set; }
    public int    DefaultPort       { get; set; } = 27015;
    public int    DefaultQueryPort  { get; set; } = 27016;
    public int    DefaultSteamPort  { get; set; } = 0;
    public int    DefaultMaxPlayers { get; set; } = 16;
    public bool   RequiresSteamLogin { get; set; }
    public bool   HasRcon           { get; set; }

    /// <summary>Start arguments with {port} {queryport} {maxplayers} {name} {ip} {dir} filled in per server.
    /// Empty = the original "-port {port} -maxplayers {maxplayers}".</summary>
    public string StartArguments    { get; set; } = string.Empty;
    /// <summary>Console command that saves and stops the server; empty = none.</summary>
    public string StopCommand       { get; set; } = string.Empty;
    /// <summary>The server saves and exits on Ctrl+C.</summary>
    public bool   UseCtrlCStop      { get; set; }
    /// <summary>The WindowsGSM plugin this game was converted from, if any.</summary>
    public string ImportedFrom      { get; set; } = string.Empty;
}
