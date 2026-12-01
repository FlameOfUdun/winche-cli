using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Winche.Functions;

namespace Winche.Cli.Emulator;

/// <summary>
/// Functions' email in the emulator: nothing is sent. Each email is printed and kept, newest last, at
/// <c>/emulator/v1/emails</c> (GET lists them, DELETE empties it), so a test or a person can read what went out.
/// </summary>
internal sealed class EmulatorEmail(TextWriter output, bool quiet) : IFunctionEmail
{
    private const int Kept = 200;
    private readonly ConcurrentQueue<object> _sent = new();
    private int _count;

    public Task<string?> SendAsync(FunctionEmailMessage message, CancellationToken ct)
    {
        var id = $"emulator-{Interlocked.Increment(ref _count)}";
        _sent.Enqueue(new
        {
            id, to = message.To, subject = message.Subject, text = message.Text, html = message.Html,
            replyTo = message.ReplyTo, fromName = message.FromName, at = DateTimeOffset.UtcNow,
        });
        while (_sent.Count > Kept && _sent.TryDequeue(out _)) { }
        if (!quiet) output.WriteLine($"  ✉ email (not sent) to {string.Join(", ", message.To)}: {message.Subject}   (all of them: /emulator/v1/emails)");
        return Task.FromResult<string?>(id);
    }

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/emulator/v1/emails", () => Results.Json(new { emails = _sent.ToArray() }));
        app.MapDelete("/emulator/v1/emails", () => { _sent.Clear(); return Results.NoContent(); });
    }
}
