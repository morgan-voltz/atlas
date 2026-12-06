using Atlas.Api.Security;
using FluentAssertions;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Masquage des propriétés structurées sensibles (Lot 2b), étendu à la politique de diffusion (doc 04 §5.7) : une
/// dénomination, un titre ou un extrait journalisé par erreur n'atteint aucun sink en clair ; le SIREN reste lisible.
/// </summary>
public sealed class SensitiveDataMaskingEnricherTests
{
    [Theory]
    [InlineData("Denomination")]
    [InlineData("NameSnapshot")]
    [InlineData("MatchedName")]
    [InlineData("Title")]
    [InlineData("FirstTitle")]
    [InlineData("Excerpt")]
    [InlineData("Password")]
    public void Identity_and_secret_properties_are_masked(string property)
    {
        LogEvent logEvent = Event(new LogEventProperty(property, new ScalarValue("ZZSENTINELLE")));

        new SensitiveDataMaskingEnricher().Enrich(logEvent, new PropertyFactory());

        logEvent.Properties[property].ToString().Should().NotContain("ZZSENTINELLE");
    }

    [Fact]
    public void The_siren_stays_readable()
    {
        LogEvent logEvent = Event(new LogEventProperty("Siren", new ScalarValue("000000018")));

        new SensitiveDataMaskingEnricher().Enrich(logEvent, new PropertyFactory());

        logEvent.Properties["Siren"].ToString().Should().Contain("000000018");
    }

    private static LogEvent Event(LogEventProperty property) =>
        new(DateTimeOffset.UtcNow, LogEventLevel.Information, null, new MessageTemplateParser().Parse("test"), [property]);

    private sealed class PropertyFactory : ILogEventPropertyFactory
    {
        public LogEventProperty CreateProperty(string name, object? value, bool destructureObjects = false) =>
            new(name, new ScalarValue(value));
    }
}
