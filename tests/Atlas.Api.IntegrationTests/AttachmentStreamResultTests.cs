using System.Diagnostics;
using Atlas.Api.Endpoints;
using Atlas.Domain.Companies.Attachments;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Réponse d'un téléchargement de pièce (F-013, docs/17 §17) exécutée sur un <see cref="DefaultHttpContext"/>, sans hôte
/// ni base : pièce copiée en entier puis libérée ; client qui ne lit plus coupé à la durée maximale de transfert ;
/// source coupée ou client parti → réponse interrompue, sans exception ; pièce libérée en fin de requête même si le
/// corps n'est jamais écrit.
/// </summary>
public sealed class AttachmentStreamResultTests : IDisposable
{
    private static readonly TimeSpan GenerousTransfer = TimeSpan.FromMinutes(5);

    private readonly RecordingLoggerProvider _logs = new();

    public void Dispose() => _logs.Dispose();

    [Fact]
    public async Task A_piece_is_copied_whole_to_the_client_then_released()
    {
        byte[] pdf = Pdf(300_000);
        var piece = new TrackedStream(new MemoryStream(pdf));
        var client = new MemoryStream();
        TestRequest request = TestRequest.Create(client);

        await Create(request, piece, GenerousTransfer).ExecuteAsync(request.Context);

        client.ToArray().Should().Equal(pdf);
        request.Context.Response.ContentType.Should().Be("application/pdf");
        request.Aborted.Should().BeFalse();
        piece.Disposed.Should().BeTrue();
        _logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_client_that_stops_reading_is_cut_at_the_maximum_transfer_duration()
    {
        // Le budget de lecture d'une pièce exclut le temps du client : sans durée maximale, un client qui ne lit plus
        // (ou à peine : Kestrel tolère 240 octets/s) gardait la connexion INPI ouverte des heures.
        var piece = new TrackedStream(new MemoryStream(Pdf(300_000)));
        TestRequest request = TestRequest.Create(new StalledClientStream());

        var elapsed = Stopwatch.StartNew();
        await Create(request, piece, TimeSpan.FromMilliseconds(300)).ExecuteAsync(request.Context);

        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        request.Aborted.Should().BeTrue("la réponse est partie : seule l'interruption signale l'échec au client");
        piece.Disposed.Should().BeTrue("la connexion INPI est libérée");
        RecordedLog warning = _logs.Entries.Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain("durée maximale de transfert");
    }

    [Fact]
    public async Task A_source_cut_after_the_response_started_aborts_it_without_throwing_or_logging_again()
    {
        // INPI muet, trop lent ou au-delà du plafond après le premier Kio : InpiBodyStream lève une IOException qu'il a
        // déjà journalisée. Ni exception non gérée (500 et « unhandled exception » au journal), ni seconde ligne.
        var piece = new TrackedStream(new CutSourceStream(Pdf(2_048)));
        TestRequest request = TestRequest.Create(new MemoryStream());

        Func<Task> execute = () => Create(request, piece, GenerousTransfer).ExecuteAsync(request.Context);

        await execute.Should().NotThrowAsync();
        request.Aborted.Should().BeTrue();
        piece.Disposed.Should().BeTrue();
        _logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_client_that_leaves_aborts_the_response_without_a_transfer_warning()
    {
        var piece = new TrackedStream(new MemoryStream(Pdf(300_000)));
        using var clientGone = new CancellationTokenSource();
        TestRequest request = TestRequest.Create(new StalledClientStream(), clientGone.Token);
        clientGone.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Create(request, piece, GenerousTransfer).ExecuteAsync(request.Context);

        request.Aborted.Should().BeTrue();
        piece.Disposed.Should().BeTrue();
        _logs.Entries.Should().BeEmpty("un client parti n'est pas un incident");
    }

    [Fact]
    public async Task The_piece_is_released_at_the_end_of_the_request_even_if_its_body_is_never_written()
    {
        // Results.Stream n'appelle pas son callback pour un HEAD ou une précondition 304/412 : la pièce — et sa
        // connexion INPI — restait alors ouverte jusqu'au finaliseur.
        var piece = new TrackedStream(new MemoryStream(Pdf(4_096)));
        TestRequest request = TestRequest.Create(new MemoryStream());

        _ = Create(request, piece, GenerousTransfer);
        await request.CompleteAsync();

        piece.Disposed.Should().BeTrue();
    }

    private IResult Create(TestRequest request, Stream piece, TimeSpan maxTransfer) =>
        AttachmentStreamResult.Create(
            request.Context,
            new AttachmentContent(piece, "application/pdf", "552032534_acte_2026-08-13_acte-1.pdf"),
            maxTransfer,
            _logs.CreateLogger("Atlas.Api.Endpoints.AttachmentStreamResult"));

    /// <summary>PDF factice de <paramref name="length"/> octets (signature puis remplissage).</summary>
    private static byte[] Pdf(int length)
    {
        byte[] pdf = new byte[length];
        Array.Fill(pdf, (byte)'x');
        "%PDF-1.7\n"u8.CopyTo(pdf);
        return pdf;
    }

    /// <summary>
    /// Requête simulée : corps de réponse fourni, interruption (<see cref="HttpContext.Abort"/>) observée, fin de
    /// requête déclenchable (rappels <c>OnCompleted</c>, comme le serveur).
    /// </summary>
    private sealed class TestRequest : IHttpRequestLifetimeFeature
    {
        private readonly RecordingResponseFeature _response = new();

        private TestRequest(Stream responseBody, CancellationToken requestAborted)
        {
            RequestAborted = requestAborted;
            Context = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
            };
            Context.Request.Method = HttpMethods.Get;
            Context.Features.Set<IHttpResponseFeature>(_response);
            Context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(responseBody));
            Context.Features.Set<IHttpRequestLifetimeFeature>(this);
        }

        public DefaultHttpContext Context { get; }

        public bool Aborted { get; private set; }

        public CancellationToken RequestAborted { get; set; }

        public static TestRequest Create(Stream responseBody, CancellationToken requestAborted = default) =>
            new(responseBody, requestAborted);

        public void Abort() => Aborted = true;

        public Task CompleteAsync() => _response.CompleteAsync();
    }

    /// <summary>Réponse qui garde ses rappels de fin de requête, pour les déclencher comme le serveur.</summary>
    private sealed class RecordingResponseFeature : HttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _onCompleted = [];

        public override void OnCompleted(Func<object, Task> callback, object state) => _onCompleted.Add((callback, state));

        public async Task CompleteAsync()
        {
            // Ordre inverse de l'enregistrement, comme Kestrel.
            for (int index = _onCompleted.Count - 1; index >= 0; index--)
            {
                await _onCompleted[index].Callback(_onCompleted[index].State);
            }
        }
    }

    /// <summary>Pièce dont on observe la libération.</summary>
    private sealed class TrackedStream(Stream inner) : ReadOnlyTestStream
    {
        public bool Disposed { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposed = true;
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>Source qui sert son début puis échoue comme <c>InpiBodyStream</c> à une borne (IOException).</summary>
    private sealed class CutSourceStream(byte[] head) : ReadOnlyTestStream
    {
        private int _position;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= head.Length)
            {
                return ValueTask.FromException<int>(new IOException("Source coupée après ses premiers octets."));
            }

            int count = Math.Min(buffer.Length, head.Length - _position);
            head.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Client qui ne lit plus : chaque écriture attend son annulation — au plus 10 s, garde-fou du test, après quoi elle
    /// échoue au lieu d'attendre sans fin (une régression fait alors échouer le test au lieu de le bloquer).
    /// </summary>
    private sealed class StalledClientStream : Stream
    {
        private static readonly TimeSpan SafetyNet = TimeSpan.FromSeconds(10);

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(SafetyNet, cancellationToken);
            throw new IOException("Client toujours muet au bout du garde-fou du test.");
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>Base des flux de lecture de test : ni écriture, ni positionnement.</summary>
    private abstract class ReadOnlyTestStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public abstract override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
