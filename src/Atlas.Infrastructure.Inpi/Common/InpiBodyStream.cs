using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Atlas.Infrastructure.Inpi.Common;

/// <summary>
/// Corps d'une réponse INPI lu en flux, borné par <see cref="InpiReadLimits"/> (docs/17 §17). Les requêtes INPI sont
/// envoyées en <see cref="HttpCompletionOption.ResponseHeadersRead"/> : le pipeline de résilience ne couvre que
/// l'attente des en-têtes, et c'est ce flux qui borne ensuite la lecture.
/// <list type="bullet">
/// <item><b>Taille</b> : un <c>Content-Length</c> au-delà du plafond est refusé avant toute lecture ; sans annonce
/// (réponse <c>chunked</c>), la lecture s'arrête dès que le plafond est franchi.</item>
/// <item><b>Inactivité</b> : chaque lecture attend l'INPI au plus
/// <see cref="InpiReadLimits.InactivityTimeout"/>.</item>
/// <item><b>Budget</b> : le temps cumulé passé à attendre l'INPI ne dépasse pas
/// <see cref="InpiReadLimits.ReadBudget"/> — un INPI qui égrène son corps octet par octet est coupé aussi. Le temps
/// que met le consommateur entre deux lectures (client qui télécharge une pièce, archive F-014) n'est pas
/// compté.</item>
/// </list>
/// Une borne atteinte ou une coupure du transport est journalisée une fois en <c>Warning</c> — opération (route sans
/// valeur), statut, type, taille annoncée, octets reçus, borne —, <b>jamais le contenu</b>, puis signalée par
/// <see cref="InpiBodyReadException"/> (une <see cref="IOException"/>). L'annulation demandée par l'appelant (client
/// HTTP parti, arrêt du job) n'est ni journalisée ni convertie : elle reste une
/// <see cref="OperationCanceledException"/>.
/// </summary>
internal sealed class InpiBodyStream : Stream
{
    private const string TooLargeTemplate =
        "INPI {Operation} : corps de réponse au-delà du plafond de {MaxBytes} octets (HTTP {StatusCode}, {MediaType}, "
        + "{ContentLength} octets annoncés, {BytesReceived} reçus) — INPI traité comme indisponible.";

    private const string StalledTemplate =
        "INPI {Operation} : aucun octet du corps de réponse reçu en {InactivitySeconds} s (HTTP {StatusCode}, "
        + "{MediaType}, {ContentLength} octets annoncés, {BytesReceived} reçus) — INPI traité comme indisponible.";

    private const string TooSlowTemplate =
        "INPI {Operation} : corps de réponse trop lent, budget de lecture de {BudgetSeconds} s épuisé (HTTP "
        + "{StatusCode}, {MediaType}, {ContentLength} octets annoncés, {BytesReceived} reçus) — INPI traité comme "
        + "indisponible.";

    private const string InterruptedTemplate =
        "INPI {Operation} : corps de réponse interrompu par le transport ({ExceptionType} ; HTTP {StatusCode}, "
        + "{MediaType}, {ContentLength} octets annoncés, {BytesReceived} reçus) — INPI traité comme indisponible.";

    private readonly HttpResponseMessage _response;
    private readonly Stream _content;
    private readonly InpiReadLimits _limits;
    private readonly ILogger _logger;
    private readonly string _operation;
    private readonly bool _ownsResponse;

    private TimeSpan _waited;
    private long _bytesReceived;
    private byte[]? _head;
    private int _headLength;
    private int _headOffset;
    private InpiBodyReadFailure? _failure;
    private bool _disposed;

    private InpiBodyStream(
        HttpResponseMessage response,
        Stream content,
        InpiReadLimits limits,
        ILogger logger,
        string operation,
        bool ownsResponse)
    {
        _response = response;
        _content = content;
        _limits = limits;
        _logger = logger;
        _operation = operation;
        _ownsResponse = ownsResponse;
    }

    /// <summary>Octets reçus de l'INPI jusqu'ici.</summary>
    public long BytesReceived => _bytesReceived;

    public override bool CanRead => !_disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>
    /// Ouvre le corps de <paramref name="response"/> en lecture bornée. Un <c>Content-Length</c> au-delà du plafond est
    /// refusé ici, avant toute lecture (<see cref="InpiBodyReadException"/>, journalisée). Avec
    /// <paramref name="ownsResponse"/>, disposer le flux dispose aussi la réponse (pièce remise à l'appelant).
    /// </summary>
    public static async Task<InpiBodyStream> OpenAsync(
        HttpResponseMessage response,
        InpiReadLimits limits,
        ILogger logger,
        string operation,
        bool ownsResponse,
        CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is long announced && announced > limits.MaxBytes)
        {
            LogTooLarge(logger, operation, response, limits, bytesReceived: 0);
            throw new InpiBodyReadException(InpiBodyReadFailure.TooLarge);
        }

        Stream content = await response.Content.ReadAsStreamAsync(ct);
        return new InpiBodyStream(response, content, limits, logger, operation, ownsResponse);
    }

    /// <summary>
    /// Lit jusqu'aux <paramref name="count"/> premiers octets du corps (moins s'il est plus court) et les garde : les
    /// lectures suivantes repartent du début du corps. À appeler avant toute autre lecture.
    /// </summary>
    public async Task<ReadOnlyMemory<byte>> PeekAsync(int count, CancellationToken ct)
    {
        if (_head is not null || _bytesReceived > 0)
        {
            throw new InvalidOperationException("La tête du corps se lit avant toute autre lecture.");
        }

        byte[] head = new byte[count];
        int filled = 0;
        while (filled < count)
        {
            int read = await ReadFromContentAsync(head.AsMemory(filled), ct);
            if (read == 0)
            {
                break;
            }

            filled += read;
        }

        _head = head;
        _headLength = filled;
        return head.AsMemory(0, filled);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (_head is not null && _headOffset < _headLength)
        {
            int count = Math.Min(buffer.Length, _headLength - _headOffset);
            _head.AsSpan(_headOffset, count).CopyTo(buffer.Span);
            _headOffset += count;
            return count;
        }

        return await ReadFromContentAsync(buffer, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>Lecture synchrone : repli pour un consommateur qui n'appelle pas les méthodes asynchrones.</summary>
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            await _content.DisposeAsync();
            if (_ownsResponse)
            {
                _response.Dispose();
            }
        }

        await base.DisposeAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _content.Dispose();
            if (_ownsResponse)
            {
                _response.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Une lecture du corps INPI, bornée par l'inactivité — ou par le reste du budget, s'il est plus court.
    /// </summary>
    private async ValueTask<int> ReadFromContentAsync(Memory<byte> buffer, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failure is { } failure)
        {
            // Lecture déjà abandonnée (et journalisée) : même issue, sans nouvelle ligne de journal.
            throw new InpiBodyReadException(failure);
        }

        TimeSpan remaining = _limits.ReadBudget - _waited;
        bool budgetBinds = remaining < _limits.InactivityTimeout;
        if (remaining <= TimeSpan.Zero)
        {
            throw Fail(InpiBodyReadFailure.TooSlow);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(budgetBinds ? remaining : _limits.InactivityTimeout);
        long started = Stopwatch.GetTimestamp();
        int read;
        try
        {
            read = await _content.ReadAsync(buffer, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _waited += Stopwatch.GetElapsedTime(started);
            throw Fail(budgetBinds ? InpiBodyReadFailure.TooSlow : InpiBodyReadFailure.Stalled);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException
                                          && !ct.IsCancellationRequested)
        {
            throw Fail(InpiBodyReadFailure.Interrupted, exception);
        }

        _waited += Stopwatch.GetElapsedTime(started);
        _bytesReceived += read;
        if (_bytesReceived > _limits.MaxBytes)
        {
            throw Fail(InpiBodyReadFailure.TooLarge);
        }

        return read;
    }

    private InpiBodyReadException Fail(InpiBodyReadFailure failure, Exception? transportFailure = null)
    {
        _failure = failure;
        if (_logger.IsEnabled(LogLevel.Warning))
        {
            switch (failure)
            {
                case InpiBodyReadFailure.TooLarge:
                    LogTooLarge(_logger, _operation, _response, _limits, _bytesReceived);
                    break;
                case InpiBodyReadFailure.Stalled:
                    _logger.LogWarning(
                        StalledTemplate,
                        _operation,
                        _limits.InactivityTimeout.TotalSeconds,
                        (int)_response.StatusCode,
                        MediaType(_response),
                        _response.Content.Headers.ContentLength,
                        _bytesReceived);
                    break;
                case InpiBodyReadFailure.TooSlow:
                    _logger.LogWarning(
                        TooSlowTemplate,
                        _operation,
                        _limits.ReadBudget.TotalSeconds,
                        (int)_response.StatusCode,
                        MediaType(_response),
                        _response.Content.Headers.ContentLength,
                        _bytesReceived);
                    break;
                default:
                    // Type seulement : le message d'une exception de transport ne cite pas le corps, mais la règle est
                    // la même partout (InpiResponseReader) — jamais d'exception dans ces journaux.
                    _logger.LogWarning(
                        InterruptedTemplate,
                        _operation,
                        transportFailure?.GetType().Name,
                        (int)_response.StatusCode,
                        MediaType(_response),
                        _response.Content.Headers.ContentLength,
                        _bytesReceived);
                    break;
            }
        }

        return new InpiBodyReadException(failure, transportFailure);
    }

    private static void LogTooLarge(
        ILogger logger,
        string operation,
        HttpResponseMessage response,
        InpiReadLimits limits,
        long bytesReceived)
    {
        if (logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                TooLargeTemplate,
                operation,
                limits.MaxBytes,
                (int)response.StatusCode,
                MediaType(response),
                response.Content.Headers.ContentLength,
                bytesReceived);
        }
    }

    private static string? MediaType(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType;
}
