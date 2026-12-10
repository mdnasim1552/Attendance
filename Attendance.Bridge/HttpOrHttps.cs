using System.IO.Pipelines;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Attendance.Bridge;

/// <summary>
/// One port for both: a machine with HTTPS on starts its connection with a TLS handshake (first byte 0x16), a machine
/// with HTTPS off starts with plain text ("GET …"). The first byte of each connection decides; for HTTPS the
/// connection is wrapped in TLS with the bridge's own certificate (<see cref="BridgeCertificate"/>).
/// </summary>
public static class HttpOrHttps
{
    private const byte TlsHandshake = 0x16;

    public static ListenOptions UseHttpOrHttps(this ListenOptions listen, X509Certificate2 certificate, ILogger log)
    {
        listen.Use(next => async connection =>
        {
            var input = connection.Transport.Input;
            var read = await input.ReadAsync(connection.ConnectionClosed);
            var isTls = !read.Buffer.IsEmpty && read.Buffer.FirstSpan[0] == TlsHandshake;
            input.AdvanceTo(read.Buffer.Start); // nothing used: the first bytes are read again below
            if (!isTls)
            {
                await next(connection);
                return;
            }

            var original = connection.Transport;
            await using var tls = new SslStream(new PipeStream(original), leaveInnerStreamOpen: true);
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ClientCertificateRequired = false,
                    ApplicationProtocols = [SslApplicationProtocol.Http11]
                }, connection.ConnectionClosed);
            }
            catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException)
            {
                log.LogWarning("HTTPS connection from {Address} failed: {Error}", connection.RemoteEndPoint, ex.Message);
                return;
            }

            var reader = PipeReader.Create(tls, new StreamPipeReaderOptions(leaveOpen: true));
            var writer = PipeWriter.Create(tls, new StreamPipeWriterOptions(leaveOpen: true));
            connection.Transport = new Duplex(reader, writer);
            try
            {
                await next(connection);
            }
            finally
            {
                await reader.CompleteAsync();
                await writer.CompleteAsync();
                connection.Transport = original;
            }
        });
        return listen;
    }

    private sealed record Duplex(PipeReader Input, PipeWriter Output) : IDuplexPipe;

    /// <summary>The connection's pipes as one stream, for <see cref="SslStream"/>.</summary>
    private sealed class PipeStream(IDuplexPipe pipe) : Stream
    {
        private readonly Stream _input = pipe.Input.AsStream(leaveOpen: true);
        private readonly Stream _output = pipe.Output.AsStream(leaveOpen: true);

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => _input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _input.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _input.ReadAsync(buffer, offset, count, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => _output.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _output.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _output.WriteAsync(buffer, offset, count, cancellationToken);
        public override void Flush() => _output.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _output.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
