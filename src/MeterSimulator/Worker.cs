using Confluent.Kafka;
using Microsoft.Extensions.Options;
using GridPulse.MeterSimulator.Avro;
using GridPulse.Shared;

namespace GridPulse.MeterSimulator;

public sealed class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly MeterReadingGenerator _generator;
    private readonly CityBlockMeterIdFactory _meterIdFactory;
    private readonly MeterSimulatorOptions _options;
    private readonly IProducer<string, MeterReadingRaw> _producer;
    private readonly AccountLookupCache _accountLookupCache;

    public Worker(
        ILogger<Worker> logger,
        MeterReadingGenerator generator,
        CityBlockMeterIdFactory meterIdFactory,
        IOptions<MeterSimulatorOptions> options,
        IProducer<string, MeterReadingRaw> producer,
        AccountLookupCache accountLookupCache)
    {
        _logger = logger;
        _generator = generator;
        _meterIdFactory = meterIdFactory;
        _options = options.Value;
        _producer = producer;
        _accountLookupCache = accountLookupCache;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // In smoke-test mode the simulator skips address/account validation so it can start
        // without real Census data. Without a populated lookup cache there are no valid
        // account IDs to attach to readings, so the producer loop is skipped entirely and
        // the process stays alive only until the host shuts down (the test sends its own
        // messages directly via ProduceAsync).
        if (_accountLookupCache.IsEmpty)
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
            return;
        }

        var meterIds = _meterIdFactory.Create(_options.StreetName, _options.StartingAddress, _options.BuildingsPerSide).Select(m => m.MeterId).ToList();
        var interval = TimeSpan.FromSeconds(_options.IntervalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            // MeterReadingGenerator holds a mutable per-meter cursor and is not thread-safe,
            // so generate all readings sequentially; the produce below is what we parallelize.
            var readings = meterIds
                .Select(id => _generator.Generate(id, _options.IntervalSeconds))
                .ToList();

            // Parallel produce: the interval is the pacing control, not per-message latency.
            // Each meter's failure is caught independently so one transient produce error
            // can't hold up the whole cycle.
            await Task.WhenAll(readings.Select(ProduceReadingAsync));

            await Task.Delay(interval, stoppingToken);
        }

        async Task ProduceReadingAsync(MeterReading reading)
        {
            var message = new Message<string, MeterReadingRaw>
            {
                Key = reading.MeterId,
                Value = new MeterReadingRaw
                {
                    MeterId = reading.MeterId,
                    AccountId = _accountLookupCache.GetAccountId(reading.MeterId).ToString(),
                    TimestampUnixMilliseconds = reading.Timestamp.ToUnixTimeMilliseconds(),
                    Kwh = reading.Kwh,
                    ReadingId = reading.ReadingId.ToString()
                }
            };

            try
            {
                await _producer.ProduceAsync("meter.readings.raw", message, stoppingToken);

                _logger.LogInformation(
                    "Sent reading {ReadingId} from {MeterId}: {Kwh} kWh at {Timestamp}",
                    reading.ReadingId, reading.MeterId, reading.Kwh, reading.Timestamp);
            }
            catch (ProduceException<string, MeterReadingRaw> ex)
            {
                _logger.LogWarning(ex,
                    "Failed to send reading {ReadingId} from {MeterId}",
                    reading.ReadingId, reading.MeterId);
            }
        }
    }
}
