using SadBot.Discord;

namespace SadBot.Modules.Minecraft;

public static class MinecraftModule
{
    public static IServiceCollection AddMinecraft(this IServiceCollection services)
    {
        services.AddOptions<MinecraftOptions>().BindConfiguration(MinecraftOptions.Section);
        services.AddSingleton<MinecraftServer>();
        services.AddSingleton<MinecraftBoard>();
        services.AddSingleton<ICommandModule, MinecraftCommands>();
        services.AddHostedService<MinecraftBoardWorker>();

        return services;
    }
}
