using System.Diagnostics;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

// ─────────────────────────────────────────────────────────────────────────────
// Azure Service Bus completion benchmark
//
// Question: how fast can a consumer settle ("complete") messages on a Service Bus
// topic subscription, using ONLY Microsoft's officially recommended pattern?
//
// Two phases, run separately so the measurement is pure consumption + settlement
// (sending is NOT on the clock):
//   populate   – fill the subscription with N messages (setup; not the headline)
//   consume    – drain the subscription and MEASURE receive + completion
//
// The consume phase mirrors the receive sample in Microsoft Learn
// "Performance best practices for Azure Service Bus" verbatim: a ServiceBusProcessor
// with AutoCompleteMessages = false, MaxConcurrentCalls, and an explicit
// await args.CompleteMessageAsync(...) inside the handler. We additionally time
// each CompleteMessageAsync call so the cost of *completion specifically* is visible,
// and offer a ReceiveAndDelete mode (no completion) as the baseline to subtract.
//
// Auth: DefaultAzureCredential (password-less). The signed-in principal / managed
// identity needs the "Azure Service Bus Data Receiver" (+ "Data Sender" for populate)
// role on the namespace.
//
//   dotnet run -- populate --namespace <ns>.servicebus.windows.net --messages 200000
//   dotnet run -- consume  --namespace <ns>.servicebus.windows.net --settle complete
// ─────────────────────────────────────────────────────────────────────────────

string Arg(string name, string def)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
}

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine(
        """
        Azure Service Bus completion benchmark

        Usage:
          populate  --namespace <fqdn> [--topic bench] [--subscription sub]
                    [--messages 200000] [--size 1024] [--batch 100] [--senders 8]
          consume   --namespace <fqdn> [--topic bench] [--subscription sub]
                    [--settle complete|autocomplete|receivedelete]
                    [--concurrency 20] [--prefetch 0] [--factories 1] [--idle-ms 5000]

        Auth is DefaultAzureCredential. Assign the signed-in identity:
          - "Azure Service Bus Data Sender"   (for populate)
          - "Azure Service Bus Data Receiver" (for consume)
        on the namespace.
        """);
    return 0;
}

var command = args[0];
var ns = Arg("--namespace", Environment.GetEnvironmentVariable("ASB_NAMESPACE") ?? "");
if (string.IsNullOrWhiteSpace(ns))
{
    Console.Error.WriteLine("error: --namespace <name>.servicebus.windows.net is required (or set ASB_NAMESPACE)");
    return 2;
}
var topic = Arg("--topic", "bench");
var subscription = Arg("--subscription", "sub");

// One credential, reused. DefaultAzureCredential walks env vars, workload/managed
// identity, then the az-cli login — works locally and in-cluster unchanged.
var credential = new DefaultAzureCredential();

return command switch
{
    "populate" => await Populate(),
    "consume" => await Consume(),
    _ => Unknown(command),
};

int Unknown(string c)
{
    Console.Error.WriteLine($"error: unknown command '{c}' (expected: populate | consume)");
    return 2;
}

// ── populate ────────────────────────────────────────────────────────────────
// Ensure topic + subscription exist, then send N messages. Batched async sends
// per Microsoft Learn ("use multiple message factories / async to raise send rate").
// This is setup: its rate is reported for context but is NOT the benchmark result.
async Task<int> Populate()
{
    var messages = int.Parse(Arg("--messages", "200000"));
    var size = int.Parse(Arg("--size", "1024"));
    var batch = int.Parse(Arg("--batch", "100"));
    var senders = int.Parse(Arg("--senders", "8"));

    Console.WriteLine($"populate  ns={ns}  topic={topic}  sub={subscription}");
    Console.WriteLine($"          messages={messages:n0}  size={size}B  batch={batch}  senders={senders}");

    var admin = new ServiceBusAdministrationClient(ns, credential);
    if (!await admin.TopicExistsAsync(topic))
        await admin.CreateTopicAsync(topic);
    if (!await admin.SubscriptionExistsAsync(topic, subscription))
        await admin.CreateSubscriptionAsync(new CreateSubscriptionOptions(topic, subscription)
        {
            // Generous lock so prefetched messages don't expire mid-benchmark.
            LockDuration = TimeSpan.FromMinutes(5),
            MaxDeliveryCount = 10,
        });

    await using var client = new ServiceBusClient(ns, credential);
    var payload = new byte[size];
    Random.Shared.NextBytes(payload);

    var sw = Stopwatch.StartNew();
    var perSender = (messages + senders - 1) / senders;
    var tasks = new List<Task>();
    for (var s = 0; s < senders; s++)
    {
        var start = s * perSender;
        var end = Math.Min(start + perSender, messages);
        if (start >= end) break;
        tasks.Add(Task.Run(async () =>
        {
            // One sender per task; the ServiceBusClient (connection) is shared, as the
            // docs recommend (reuse factories/clients, don't recreate per message).
            var sender = client.CreateSender(topic);
            var current = await sender.CreateMessageBatchAsync();
            for (var i = start; i < end; i++)
            {
                var msg = new ServiceBusMessage(payload) { MessageId = Guid.NewGuid().ToString("N") };
                if (current.Count >= batch || !current.TryAddMessage(msg))
                {
                    await sender.SendMessagesAsync(current);
                    current.Dispose();
                    current = await sender.CreateMessageBatchAsync();
                    if (!current.TryAddMessage(msg))
                        throw new InvalidOperationException($"single {size}B message exceeds the batch size limit");
                }
            }
            if (current.Count > 0) await sender.SendMessagesAsync(current);
            current.Dispose();
            await sender.DisposeAsync();
        }));
    }
    await Task.WhenAll(tasks);
    sw.Stop();

    var secs = sw.Elapsed.TotalSeconds;
    Console.WriteLine($"\n  SENT {messages:n0} msgs in {secs:0.00}s = {messages / secs:n0} msg/s "
                      + $"({messages / secs * size / 1_048_576.0:0.0} MB/s)  [setup, not the benchmark]");
    return 0;
}

// ── consume ─────────────────────────────────────────────────────────────────
// Drain the subscription and measure. The handler body is Microsoft Learn's receive
// sample; we only add timing around CompleteMessageAsync and the message counter.
async Task<int> Consume()
{
    var settle = Arg("--settle", "complete");          // complete | autocomplete | receivedelete
    var concurrency = int.Parse(Arg("--concurrency", "20"));  // doc sample uses MaxConcurrentCalls = 20
    var prefetch = int.Parse(Arg("--prefetch", "0"));
    var factories = int.Parse(Arg("--factories", "1"));       // "use multiple message factories to create receivers"
    var idleMs = int.Parse(Arg("--idle-ms", "5000"));         // stop when the subscription runs dry

    var receiveMode = settle == "receivedelete"
        ? ServiceBusReceiveMode.ReceiveAndDelete
        : ServiceBusReceiveMode.PeekLock;
    var autoComplete = settle == "autocomplete";

    Console.WriteLine($"consume   ns={ns}  topic={topic}  sub={subscription}");
    Console.WriteLine($"          settle={settle}  receiveMode={receiveMode}  autoComplete={autoComplete}");
    Console.WriteLine($"          concurrency={concurrency}  prefetch={prefetch}  factories={factories}  idle-ms={idleMs}");

    // Sample the payload size so we can report MB/s and MB/s-per-MU against Microsoft's
    // published "~4 MB/s per Messaging Unit of egress" figure.
    var sizeBytes = await SamplePayloadSize();

    var count = 0L;
    var firstTicks = 0L;
    var lastTicks = 0L;
    // Completion-latency samples (ticks). Reservoir-free: we keep all, capped, to compute
    // percentiles. Cap avoids unbounded memory on huge runs.
    var completeLat = new List<long>(capacity: 1_000_000);
    var latLock = new object();

    var clients = new List<ServiceBusClient>();
    var processors = new List<ServiceBusProcessor>();
    for (var f = 0; f < Math.Max(1, factories); f++)
    {
        // "Use multiple message factories to create receivers" — each factory is its own
        // ServiceBusClient (its own AMQP connection).
        var client = new ServiceBusClient(ns, credential);
        clients.Add(client);
        var processor = client.CreateProcessor(topic, subscription, new ServiceBusProcessorOptions
        {
            AutoCompleteMessages = autoComplete,   // false for the explicit-complete and receivedelete modes
            MaxConcurrentCalls = concurrency,
            PrefetchCount = prefetch,
            ReceiveMode = receiveMode,
        });
        processor.ProcessMessageAsync += async procArgs =>
        {
            var now = DateTime.UtcNow.Ticks;
            Interlocked.CompareExchange(ref firstTicks, now, 0);
            Interlocked.Increment(ref count);
            Volatile.Write(ref lastTicks, now);

            // The ONE line under test. In PeekLock this is a separate broker round-trip
            // (Microsoft Learn: PeekLock = "a request to receive" then "a request to complete").
            if (settle == "complete")
            {
                var sw = Stopwatch.GetTimestamp();
                await procArgs.CompleteMessageAsync(procArgs.Message);
                var elapsed = Stopwatch.GetTimestamp() - sw;
                lock (latLock) if (completeLat.Count < completeLat.Capacity) completeLat.Add(elapsed);
            }
            // autocomplete: the processor completes for us after the handler returns.
            // receivedelete: nothing to complete; the message was deleted on receive.
        };
        processor.ProcessErrorAsync += e =>
        {
            Console.Error.WriteLine($"  recv error: {e.Exception.Message}");
            return Task.CompletedTask;
        };
        processors.Add(processor);
    }

    await Task.WhenAll(processors.Select(p => p.StartProcessingAsync()));

    // Drain until idle: stop once no message has arrived for idleMs (and at least one has).
    var hardCap = DateTime.UtcNow.AddMinutes(15);
    while (DateTime.UtcNow < hardCap)
    {
        await Task.Delay(Math.Min(idleMs, 500));
        var last = Volatile.Read(ref lastTicks);
        if (last != 0 && (DateTime.UtcNow.Ticks - last) / TimeSpan.TicksPerMillisecond >= idleMs)
            break;
    }

    await Task.WhenAll(processors.Select(p => p.StopProcessingAsync()));
    foreach (var p in processors) await p.DisposeAsync();
    foreach (var c in clients) await c.DisposeAsync();

    var total = Interlocked.Read(ref count);
    var first = Volatile.Read(ref firstTicks);
    var last2 = Volatile.Read(ref lastTicks);
    var secs = first == 0 ? 0 : (last2 - first) / (double)TimeSpan.TicksPerSecond;
    var mbps = secs > 0 ? total * sizeBytes / 1_048_576.0 / secs : 0;

    Console.WriteLine();
    Console.WriteLine($"  RESULT settle={settle}");
    Console.WriteLine($"    received   : {total:n0} msgs");
    Console.WriteLine($"    wall time  : {secs:0.00}s");
    Console.WriteLine($"    throughput : {(secs > 0 ? total / secs : 0):n0} msg/s  ({mbps:0.0} MB/s)");
    if (settle == "complete" && completeLat.Count > 0)
    {
        completeLat.Sort();
        double Ms(long t) => t * 1000.0 / Stopwatch.Frequency;
        double P(double q) => Ms(completeLat[(int)Math.Clamp(q * completeLat.Count, 0, completeLat.Count - 1)]);
        Console.WriteLine($"    CompleteMessageAsync latency ms: "
                          + $"p50={P(0.50):0.0}  p95={P(0.95):0.0}  p99={P(0.99):0.0}  max={Ms(completeLat[^1]):0.0}  "
                          + $"(n={completeLat.Count:n0})");
    }
    Console.WriteLine();
    Console.WriteLine($"  Microsoft Learn states ~4.0 MB/s of egress per Messaging Unit. "
                      + $"This run: {mbps:0.0} MB/s total.");
    return 0;
}

// Peek (don't settle) one message to learn the payload size for MB/s reporting.
async Task<int> SamplePayloadSize()
{
    try
    {
        await using var client = new ServiceBusClient(ns, credential);
        var receiver = client.CreateReceiver(topic, subscription);
        var peeked = await receiver.PeekMessageAsync();
        await receiver.DisposeAsync();
        var n = peeked?.Body.ToArray().Length ?? 1024;
        return n > 0 ? n : 1024;
    }
    catch
    {
        return 1024; // fall back to the populate default
    }
}
