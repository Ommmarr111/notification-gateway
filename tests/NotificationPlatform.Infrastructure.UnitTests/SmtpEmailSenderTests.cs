using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Infrastructure.Email;

namespace NotificationPlatform.Infrastructure.UnitTests;

public sealed class SmtpDisconnectTests
{
    private static readonly EmailMessage Message = new(Guid.CreateVersion7(), "jane@example.com", "s", "b");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SmtpEmailSender CreateSender(int port) => new(
        Options.Create(new SmtpOptions { Host = "127.0.0.1", Port = port }),
        NullLogger<SmtpEmailSender>.Instance);

    [Fact]
    public async Task Cancellation_during_quit_does_not_undo_an_accepted_email()
    {
        // The attempt timeout / shutdown fires after the 250, while the server hangs on QUIT.
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var server = new HangsOnQuitSmtpServer(onQuit: caller.Cancel);

        var result = await CreateSender(server.Port).SendAsync(Message, caller.Token);

        result.ShouldBe(EmailSendResult.Sent());
        caller.IsCancellationRequested.ShouldBeTrue();
        server.AcceptedMessages.ShouldBe(1);
    }

    [Fact]
    public async Task A_server_that_never_answers_quit_only_costs_the_short_disconnect_timeout()
    {
        using var server = new HangsOnQuitSmtpServer(onQuit: () => { });

        var result = await CreateSender(server.Port).SendAsync(Message, Ct).WaitAsync(TimeSpan.FromSeconds(8), Ct);

        result.ShouldBe(EmailSendResult.Sent()); // well before the 10s SMTP command timeout
    }

    /// <summary>Just enough SMTP to accept one email, then ignore QUIT.</summary>
    private sealed class HangsOnQuitSmtpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Action _onQuit;

        public HangsOnQuitSmtpServer(Action onQuit)
        {
            _onQuit = onQuit;
            _listener.Start();
            _ = ServeAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int AcceptedMessages { get; private set; }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Dispose();
            _stop.Dispose();
        }

        private async Task ServeAsync()
        {
            var stop = _stop.Token;
            using var client = await _listener.AcceptTcpClientAsync(stop);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);

            Task Reply(string line) => stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"), stop).AsTask();

            await Reply("220 test");
            while (await reader.ReadLineAsync(stop) is { } command)
            {
                if (command.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await Reply("354 go ahead");
                    while (await reader.ReadLineAsync(stop) is { } line && line != ".")
                    {
                    }

                    AcceptedMessages++;
                    await Reply("250 accepted");
                }
                else if (command.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    _onQuit();
                    await Task.Delay(Timeout.Infinite, stop);
                }
                else
                {
                    await Reply("250 ok");
                }
            }
        }
    }
}
