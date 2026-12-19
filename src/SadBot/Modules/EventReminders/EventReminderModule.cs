using System.Net.Http.Headers;
using Crovus.Rest;
using Microsoft.Extensions.Options;
using SadBot.Discord;

namespace SadBot.Modules.EventReminders;

public static class EventReminderModule
{
    public static IServiceCollection AddEventReminders(this IServiceCollection services)
    {
        services.AddHttpClient<DiscordEvents>((provider, http) =>
        {
            var discord = new DiscordRestOptions
            {
                Token = provider.GetRequiredService<IOptions<DiscordOptions>>().Value.Token
            };

            http.BaseAddress = discord.BuildBaseAddress();
            http.Timeout = TimeSpan.FromSeconds(10);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(discord.TokenType, discord.Token);
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", discord.UserAgent);
        });
        services.AddSingleton<ICommandModule, EventReminderCommands>();
        services.AddHostedService<EventReminderScheduler>();

        return services;
    }
}
