using System.Globalization;
using System.Text.RegularExpressions;
using Atlas.Application.Common;
using Atlas.Infrastructure.Inpi.Common;
using Atlas.Infrastructure.Security.Jwt;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Verrou de régression des durées de la configuration réelle de l'API (ses <c>appsettings*.json</c>, liés comme au
/// démarrage). Piège visé : un <see cref="TimeSpan"/> s'écrit « [j.]hh:mm[:ss] » et .NET lit « 24:00:00 » comme
/// « j:hh:mm », soit 24 JOURS — ce qui faisait vivre le lien de vérification d'email 24 jours au lieu de 24 h.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed partial class ConfigurationDurationsTests(AtlasApiFactory factory)
{
    [Fact]
    public void Auth_durations_bound_by_the_api_are_the_intended_ones()
    {
        AuthSettings auth = factory.Services.GetRequiredService<AuthSettings>();

        auth.EmailVerificationTokenLifetime.Should().Be(TimeSpan.FromHours(24));
        auth.PasswordResetTokenLifetime.Should().Be(TimeSpan.FromHours(1));
        auth.RefreshTokenLifetime.Should().Be(TimeSpan.FromDays(30));
        auth.AccessTokenLifetime.Should().Be(TimeSpan.FromMinutes(15));
        auth.LockoutDuration.Should().Be(TimeSpan.FromMinutes(15));
        auth.UserStatusCacheDuration.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Other_configured_durations_are_the_intended_ones()
    {
        factory.Services.GetRequiredService<IOptions<JwtOptions>>().Value.AccessTokenMinutes.Should().Be(15);
        factory.Services.GetRequiredService<IOptions<InpiOptions>>().Value.TokenLifetimeFallback
            .Should().Be(TimeSpan.FromHours(1));
    }

    [Fact]
    public void No_configured_duration_writes_24_hours_or_more_without_a_day_part()
    {
        // Garde générique, valable aussi pour les clés à venir : toute valeur « h:mm[:ss] » dont la première
        // composante atteint 24 est lue en jours (ou rejetée) par TimeSpan. Écrire « 1.00:00:00 » pour 24 h.
        string contentRoot = factory.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        string[] files = Directory.GetFiles(contentRoot, "appsettings*.json");
        files.Select(Path.GetFileName).Should().Contain("appsettings.json");

        var misleading = new List<string>();
        foreach (string file in files)
        {
            IConfigurationRoot configuration = new ConfigurationBuilder().AddJsonFile(file).Build();
            foreach ((string key, string? value) in configuration.AsEnumerable())
            {
                Match match = DurationWithoutDayPart().Match(value ?? string.Empty);
                if (match.Success && int.Parse(match.Groups["first"].Value, CultureInfo.InvariantCulture) >= 24)
                {
                    misleading.Add($"{Path.GetFileName(file)} : {key} = « {value} »");
                }
            }
        }

        misleading.Should().BeEmpty("« 24:00:00 » vaut 24 jours pour TimeSpan : écrire la durée en « j.hh:mm:ss »");
    }

    [GeneratedRegex(@"^\s*(?<first>\d+):\d{2}(:\d{2}(\.\d+)?)?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex DurationWithoutDayPart();
}
