using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Atlas.Infrastructure.Inpi.Common;
using FluentAssertions;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Bornes de lecture d'un corps INPI (docs/17 §17) : taille annoncée ou constatée, inactivité, budget d'attente
/// cumulée — dont le temps du consommateur est exclu —, coupure du transport. Chaque borne atteinte est journalisée une
/// fois, sans contenu ; l'annulation de l'appelant n'est ni convertie ni journalisée.
/// </summary>
public sealed class InpiBodyStreamTests
{
    private const string Operation = "GET actes/{id}/download";

    private static readonly InpiReadLimits Generous =
        new(MaxBytes: 1024 * 1024, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));

    private readonly CapturingLogger<InpiBodyStreamTests> _log = new();

    [Fact]
    public async Task A_body_within_the_limits_is_read_entirely_without_warning()
    {
        byte[] data = Bytes(10_000);
        using HttpResponseMessage response = Response(ScriptedBodyStream.Immediate(data), announcedLength: data.Length);

        await using InpiBodyStream body = await Open(response, Generous);

        (await ReadAllAsync(body)).Should().Equal(data);
        body.BytesReceived.Should().Be(data.Length);
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_length_announced_beyond_the_ceiling_is_refused_before_any_read()
    {
        var inner = ScriptedBodyStream.Immediate(Bytes(10));
        using HttpResponseMessage response = Response(inner, announcedLength: 5_000);

        Func<Task> open = () => Open(response, Generous with { MaxBytes = 4_096 });

        (await open.Should().ThrowAsync<InpiBodyReadException>()).Which.Failure.Should().Be(InpiBodyReadFailure.TooLarge);
        inner.ReadCalls.Should().Be(0, "le Content-Length suffit à refuser, sans rien lire");
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be(Operation);
        warning.Properties["MaxBytes"].Should().Be(4_096L);
        warning.Properties["ContentLength"].Should().Be(5_000L);
        warning.Properties["BytesReceived"].Should().Be(0L);
    }

    [Fact]
    public async Task A_body_without_announced_length_is_cut_once_it_crosses_the_ceiling()
    {
        // Réponse « chunked » sans Content-Length : seule la lecture révèle la taille.
        using HttpResponseMessage response = Response(
            ScriptedBodyStream.Trickling(Bytes(1_000), TimeSpan.Zero, count: 10), announcedLength: null);
        await using InpiBodyStream body = await Open(response, Generous with { MaxBytes = 4_096 });

        Func<Task> read = () => ReadAllAsync(body);

        (await read.Should().ThrowAsync<InpiBodyReadException>()).Which.Failure.Should().Be(InpiBodyReadFailure.TooLarge);
        body.BytesReceived.Should().BeLessThanOrEqualTo(5_000, "lecture arrêtée au segment qui franchit le plafond");
        // Une nouvelle lecture échoue de même, sans seconde ligne de journal.
        await read.Should().ThrowAsync<InpiBodyReadException>();
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Message.Should().Contain("au-delà du plafond");
        warning.Properties["MaxBytes"].Should().Be(4_096L);
        warning.Properties["ContentLength"].Should().BeNull();
    }

    [Fact]
    public async Task A_body_that_falls_silent_is_abandoned_after_the_inactivity_timeout()
    {
        // INPI qui cale après ses en-têtes et un premier fragment : avant correctif, attente sans fin.
        var inner = new ScriptedBodyStream([(TimeSpan.Zero, Bytes(100))], stallWhenExhausted: true);
        using HttpResponseMessage response = Response(inner, announcedLength: 50_000);
        var limits = new InpiReadLimits(1024 * 1024, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(30));
        await using InpiBodyStream body = await Open(response, limits);

        var elapsed = Stopwatch.StartNew();
        Func<Task> read = () => ReadAllAsync(body);

        (await read.Should().ThrowAsync<InpiBodyReadException>()).Which.Failure.Should().Be(InpiBodyReadFailure.Stalled);
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Message.Should().Contain("aucun octet du corps de réponse reçu");
        warning.Properties["InactivitySeconds"].Should().Be(0.3);
        warning.Properties["BytesReceived"].Should().Be(100L);
        warning.Properties["ContentLength"].Should().Be(50_000L);
    }

    [Fact]
    public async Task A_trickling_body_is_cut_by_the_read_budget_although_each_read_is_short()
    {
        // Un octet toutes les 50 ms : jamais 1 s sans rien recevoir, mais 400 ms d'attente cumulée au plus.
        using HttpResponseMessage response = Response(
            ScriptedBodyStream.Trickling([0x25], TimeSpan.FromMilliseconds(50), count: 1_000), announcedLength: null);
        var limits = new InpiReadLimits(1024 * 1024, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(400));
        await using InpiBodyStream body = await Open(response, limits);

        var elapsed = Stopwatch.StartNew();
        Func<Task> read = () => ReadAllAsync(body);

        (await read.Should().ThrowAsync<InpiBodyReadException>()).Which.Failure.Should().Be(InpiBodyReadFailure.TooSlow);
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        body.BytesReceived.Should().BeInRange(1, 20);
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Message.Should().Contain("budget de lecture");
        warning.Properties["BudgetSeconds"].Should().Be(0.4);
    }

    [Fact]
    public async Task Time_spent_by_the_consumer_between_reads_is_not_charged_to_the_budget()
    {
        // Client lent (ou archive) : 5 pauses de 100 ms entre les lectures, budget de 200 ms. Seule l'attente de l'INPI
        // compte — ici nulle.
        using HttpResponseMessage response = Response(
            ScriptedBodyStream.Trickling(Bytes(10), TimeSpan.Zero, count: 5), announcedLength: 50);
        var limits = new InpiReadLimits(1024, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200));
        await using InpiBodyStream body = await Open(response, limits);

        byte[] buffer = new byte[10];
        int total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer)) > 0)
        {
            total += read;
            await Task.Delay(100);
        }

        total.Should().Be(50);
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancellation_by_the_caller_stays_a_cancellation_and_is_not_logged()
    {
        // Client HTTP parti, arrêt du job : ce n'est pas une panne de l'INPI.
        using HttpResponseMessage response = Response(
            new ScriptedBodyStream([], stallWhenExhausted: true), announcedLength: null);
        await using InpiBodyStream body = await Open(response, Generous);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        Func<Task> read = async () => _ = await body.ReadAsync(new byte[16], cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_transport_failure_is_an_interruption_logged_by_type_only()
    {
        var inner = new ScriptedBodyStream(
            [(TimeSpan.Zero, Bytes(64))],
            failWhenExhausted: new IOException("connexion coupée — extrait-du-corps-secret"));
        using HttpResponseMessage response = Response(inner, announcedLength: 1_000);
        await using InpiBodyStream body = await Open(response, Generous);

        Func<Task> read = () => ReadAllAsync(body);

        InpiBodyReadException exception = (await read.Should().ThrowAsync<InpiBodyReadException>()).Which;
        exception.Failure.Should().Be(InpiBodyReadFailure.Interrupted);
        exception.InnerException.Should().BeOfType<IOException>();
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["ExceptionType"].Should().Be(nameof(IOException));
        warning.Exception.Should().BeNull();
        warning.AllText.Should().NotContain("extrait-du-corps-secret");
    }

    [Fact]
    public async Task The_peeked_head_is_replayed_by_the_following_reads()
    {
        byte[] data = [.. "%PDF-1.7\n"u8, .. Bytes(3_000)];
        using HttpResponseMessage response = Response(
            ScriptedBodyStream.Trickling(data, TimeSpan.Zero, count: 1), announcedLength: data.Length);
        await using InpiBodyStream body = await Open(response, Generous);

        ReadOnlyMemory<byte> head = await body.PeekAsync(1024, CancellationToken.None);

        head.ToArray().Should().Equal(data[..1024]);
        (await ReadAllAsync(body)).Should().Equal(data);
    }

    [Fact]
    public async Task A_stream_that_owns_its_response_disposes_it()
    {
        HttpResponseMessage response = Response(ScriptedBodyStream.Immediate(Bytes(10)), announcedLength: 10);
        InpiBodyStream body = await InpiBodyStream.OpenAsync(
            response, Generous, _log, Operation, ownsResponse: true, CancellationToken.None);

        await body.DisposeAsync();

        Func<Task> reuse = () => response.Content.ReadAsByteArrayAsync();
        await reuse.Should().ThrowAsync<ObjectDisposedException>();
    }

    private Task<InpiBodyStream> Open(HttpResponseMessage response, InpiReadLimits limits) =>
        InpiBodyStream.OpenAsync(response, limits, _log, Operation, ownsResponse: false, CancellationToken.None);

    private static HttpResponseMessage Response(Stream body, long? announcedLength)
    {
        var content = new StreamContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Headers.ContentLength = announcedLength;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static byte[] Bytes(int count) => Encoding.ASCII.GetBytes(new string('x', count));

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }
}
