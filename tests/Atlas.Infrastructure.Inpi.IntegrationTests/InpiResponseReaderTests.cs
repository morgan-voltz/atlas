using System.Net;
using System.Text.Json;
using Atlas.Infrastructure.Inpi.Common;
using FluentAssertions;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// <see cref="InpiResponseReader.TryMap{TResult}"/> ne traite en corps illisible que ce que System.Text.Json lève en
/// décodant le <see cref="JsonElement"/> ; toute autre <see cref="InvalidOperationException"/> du mapping est un bug
/// et doit rester visible (HTTP 500), pas être maquillée en indisponibilité de l'INPI.
/// </summary>
public sealed class InpiResponseReaderTests : IDisposable
{
    private readonly CapturingLogger<InpiResponseReaderTests> _log = new();

    private readonly HttpResponseMessage _response = new(HttpStatusCode.OK);

    public void Dispose() => _response.Dispose();

    [Fact]
    public void TryMap_treats_a_string_that_system_text_json_cannot_decode_as_an_unreadable_body()
    {
        JsonElement body = JsonSerializer.Deserialize<JsonElement>("""{ "denomination": "ACME \ud83d" }""");

        (bool mapped, string? value) = InpiResponseReader.TryMap(
            _response, _log, "GET test", () => body.GetProperty("denomination").GetString());

        mapped.Should().BeFalse();
        value.Should().BeNull();
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be("GET test");
        warning.Exception.Should().BeNull();
        warning.AllText.Should().NotContain("ACME");
    }

    [Fact]
    public void TryMap_lets_an_invalid_operation_raised_outside_system_text_json_propagate()
    {
        Action map = () => InpiResponseReader.TryMap<string>(
            _response, _log, "GET test", () => throw new InvalidOperationException("bug de mapping"));

        map.Should().Throw<InvalidOperationException>().WithMessage("bug de mapping");
        _log.Warnings.Should().BeEmpty();
    }
}
