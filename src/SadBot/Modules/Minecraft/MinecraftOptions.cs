namespace SadBot.Modules.Minecraft;

public sealed class MinecraftOptions
{
    public const string Section = "Minecraft";

    public string Address { get; set; } = string.Empty;

    public int Port { get; set; } = 25565;

    public int RconPort { get; set; } = 25575;

    public string? RconPassword { get; set; }

    public string ModpackName { get; set; } = "Minecraft";

    public string ModpackUrl { get; set; } = "https://www.curseforge.com/minecraft";

    public string? ModpackLogoUrl { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Address);

    public bool HasRcon => !string.IsNullOrWhiteSpace(RconPassword);
}
