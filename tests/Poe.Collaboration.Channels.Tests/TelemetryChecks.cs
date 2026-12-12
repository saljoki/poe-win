using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Net.Http;
using Poe.Collaboration.Channels;

// The production handler under every in-process telemetry listener the runtime offers. The connection is refused by a
// local callback, so nothing leaves the machine; everything the runtime emits before that is captured and searched for
// the token. The callback also sees the request exactly as it would go on the wire, so trace headers can be checked.
internal static class TelemetryChecks
{
    sealed class Events : EventListener
    {
        public readonly List<string> Seen = [];
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name is "System.Net.Http" or "System.Net.Sockets" or "System.Net.Security" or "System.Net.NameResolution" or
                "Microsoft-Diagnostics-DiagnosticSource")
                EnableEvents(source, EventLevel.LogAlways, EventKeywords.All);
        }
        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            lock (Seen) Seen.Add(e.EventSource.Name + ":" + e.EventName + ":" + string.Join("|", e.Payload ?? []));
        }
    }

    sealed class Diagnostics : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
    {
        public readonly List<string> Seen = [];
        public void OnNext(DiagnosticListener value) { if (value.Name == "HttpHandlerDiagnosticListener") value.Subscribe(this); }
        public void OnNext(KeyValuePair<string, object?> value) { lock (Seen) Seen.Add(value.Key + ":" + value.Value); }
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    internal static async Task Run(Action<bool, string> check, string token, MemorySecrets secrets, string dir)
    {
        var activities = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { lock (activities) activities.Add(a.OperationName + ":" + a.DisplayName + ":" + string.Join("|", a.TagObjects.Select(t => t.Key + "=" + t.Value))); },
        };
        ActivitySource.AddActivityListener(listener);
        using var events = new Events();
        var diagnostics = new Diagnostics();
        using var subscription = DiagnosticListener.AllListeners.Subscribe(diagnostics);
        using var parent = new Activity("poe.test").Start();

        var wire = new List<string>();
        var handler = ChannelHttp.CreateHandler(null);
        handler.ConnectCallback = (context, _) =>
        {
            var m = context.InitialRequestMessage;
            lock (wire) wire.Add(m.RequestUri + " " + string.Join(";", m.Headers.Select(h => h.Key + "=" + string.Join(",", h.Value))));
            throw new HttpRequestException("refused locally");
        };
        var options = new TelegramRoomsOptions("rooms-telegram", 4242424242, 123456789, Path.Combine(dir, "telemetry.cursor"));
        secrets.Put(options.Secret, token);
        using (var transport = new TelegramRoomsTransport(options, secrets, handler))
        {
            try { await transport.ReceiveAsync(default); } catch (ChannelTransportException) { }
        }
        handler.Dispose();
        await Task.Delay(200);
        string secretPart = token[(token.IndexOf(':') + 1)..];
        check(wire.Count == 1 && wire[0].Contains(secretPart), "Telemetry: the request reached the (refused) connection with the token only in its path");
        check(!wire[0].Contains("traceparent", StringComparison.OrdinalIgnoreCase) && !wire[0].Contains("tracestate", StringComparison.OrdinalIgnoreCase) &&
              !wire[0].Contains("baggage", StringComparison.OrdinalIgnoreCase) && !wire[0].Contains("Request-Id", StringComparison.OrdinalIgnoreCase),
            "Telemetry: no trace context header is sent to the provider, even under an active parent activity");
        string all;
        lock (activities) lock (events.Seen) lock (diagnostics.Seen)
            all = string.Join("\n", activities.Concat(events.Seen).Concat(diagnostics.Seen));
        Console.WriteLine($"Telemetry captured {activities.Count} activities, {events.Seen.Count} events, {diagnostics.Seen.Count} diagnostics");
        check(!all.Contains(secretPart, StringComparison.Ordinal), "Telemetry: no activity, EventSource event or diagnostic event carries the token");
    }
}
