// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.IO.Pipelines;
using Headless.Checks;
using Headless.Tus.Internal;
using tusdotnet.Models;

namespace Headless.Tus;

public sealed partial class TusS3Store
{
    /// <summary>
    /// Reads a PATCH body from a <c>PipeReader</c> and stores it as equal-size parts and a short tail, returning the
    /// number of bytes this request durably appended.
    /// </summary>
    /// <param name="fileId">the TUS file identifier</param>
    /// <param name="pipeReader">the pipeline reader supplying the PATCH request body</param>
    /// <param name="cancellationToken">
    /// the request token; it stops only the reading of the body, because tusdotnet cancels it when the client
    /// disconnects and the bytes received by then are still stored, within <see cref="TusS3StoreOptions.PersistTimeout"/>
    /// </param>
    /// <returns>bytes appended by this PATCH request</returns>
    /// <remarks>
    /// <inheritdoc cref="AppendDataAsync(string, Stream, CancellationToken)" path="/remarks/node()"/>
    /// A cancelled read is a disconnect: the bytes it hands over are stored before the reader stops.
    /// </remarks>
    /// <inheritdoc cref="AppendDataAsync(string, Stream, CancellationToken)" path="/exception"/>
    public async Task<long> AppendDataAsync(string fileId, PipeReader pipeReader, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(pipeReader);
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);
        var keys = _Keys();

        ReadResult result = default;
        var hasActiveRead = false;

        try
        {
            var upload = await _LoadForAppendAsync(keys, fileId, cancellationToken).ConfigureAwait(false);

            if (!_AcceptsBytes(upload))
            {
                var bodyBytes = await _DrainAsync(pipeReader, cancellationToken).ConfigureAwait(false);

                return await _AppendToFullUploadAsync(keys, fileId, upload, bodyBytes).ConfigureAwait(false);
            }

            await using var writer = await _BeginAppendAsync(keys, fileId, upload).ConfigureAwait(false);

            if (!writer.Halted)
            {
                do
                {
                    try
                    {
                        result = await pipeReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                        hasActiveRead = true;
                    }
                    catch (OperationCanceledException)
                    {
                        writer.OnClientDisconnected();

                        break;
                    }

                    var keepReading = await _CopyAsync(result.Buffer, writer).ConfigureAwait(false);

                    // Every byte was copied into the writer's own buffers, so all of it is consumed: once the client is
                    // gone, bytes left in the pipe could not be read again.
                    hasActiveRead = false;
                    pipeReader.AdvanceTo(result.Buffer.End);

                    if (!keepReading)
                    {
                        break;
                    }

                    if (result.IsCanceled || cancellationToken.IsCancellationRequested)
                    {
                        writer.OnClientDisconnected();

                        break;
                    }
                } while (!result.IsCompleted);
            }

            await pipeReader.CompleteAsync().ConfigureAwait(false);

            return await _CommitAppendAsync(keys, fileId, writer).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogS3AppendFailed(e, fileId);

            // Completing the reader keeps Kestrel from reporting the abandoned body as a connection abort.
            // Guard AdvanceTo and CompleteAsync separately so an AdvanceTo failure never skips CompleteAsync.
            if (hasActiveRead)
            {
                try
                {
                    pipeReader.AdvanceTo(result.Buffer.End);
                }
#pragma warning disable ERP022 // A cleanup fault must not replace the exception that is already propagating.
                catch
                {
                    // The reader may already be advanced; still complete it below.
                }
#pragma warning restore ERP022
            }

            try
            {
                await pipeReader.CompleteAsync().ConfigureAwait(false);
            }
#pragma warning disable ERP022 // A cleanup fault must not replace the exception that is already propagating.
            catch
            {
                // The reader may already be completed; the original failure is what the caller needs.
            }
#pragma warning restore ERP022

            throw;
        }
    }

    private static async Task<long> _DrainAsync(PipeReader pipeReader, CancellationToken cancellationToken)
    {
        var total = 0L;

        try
        {
            while (true)
            {
                var result = await pipeReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                total += result.Buffer.Length;
                pipeReader.AdvanceTo(result.Buffer.End);

                if (result.IsCompleted || result.IsCanceled)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client went away; nothing it sent is kept, so there is nothing more to read.
        }

        await pipeReader.CompleteAsync().ConfigureAwait(false);

        return total;
    }

    private static async ValueTask<bool> _CopyAsync(ReadOnlySequence<byte> source, TusS3PartWriter writer)
    {
        while (!source.IsEmpty)
        {
            var destination = writer.GetBuffer();
            var take = (int)Math.Min(source.Length, destination.Length);
            source.Slice(0, take).CopyTo(destination.Span);
            source = source.Slice(take);

            if (!await writer.AdvanceAsync(take).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }
}
