using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GridPulse.Billing;

public sealed class InvoiceGenerator(
    BillingDbContext dbContext,
    IOptions<RatePlanOptions> ratePlanOptions,
    IOptions<BillingOptions> billingOptions,
    IBillingInvoiceGeneratedPublisher publisher)
{
    private static readonly Meter _meter = new Meter("gridpulse-invoice-generator");
    private static readonly Histogram<double> _generationLatencyHistogram = _meter.CreateHistogram<double>("gridpulse_invoice_generation_duration_seconds", description: "Duration of invoice generation in seconds", unit: "s");
    public async Task<Invoice> GenerateAsync(string accountId, DateTimeOffset periodStart, DateTimeOffset periodEnd, double totalKwh, CancellationToken cancellationToken)
    {
        var generationStart = Stopwatch.GetTimestamp();
        var ratePlanType = billingOptions.Value.DefaultRatePlanType;
        var ratePlan = CreateRatePlan(ratePlanType, ratePlanOptions.Value);
        var hourlyUsage = new List<HourlyUsageSnapshot> { new(accountId, periodStart, periodEnd, totalKwh) };
        var amountDue = ratePlan.CalculateCost(hourlyUsage);

        var invoice = await dbContext.Invoices.FirstOrDefaultAsync(
            i => i.AccountId == accountId && i.PeriodStart == periodStart && i.PeriodEnd == periodEnd && i.RatePlanType == ratePlanType,
            cancellationToken);

        if (invoice is null)
        {
            invoice = new Invoice
            {
                Id = Guid.NewGuid(),
                AccountId = accountId,
                PeriodStart = periodStart,
                PeriodEnd = periodEnd,
                RatePlanType = ratePlanType
            };
            dbContext.Invoices.Add(invoice);
        }

        invoice.TotalKwh = totalKwh;
        invoice.AmountDue = amountDue;
        invoice.GeneratedAt = DateTimeOffset.UtcNow;
        invoice.DueDate = invoice.GeneratedAt.AddDays(billingOptions.Value.PaymentTermsDays);

        await dbContext.SaveChangesAsync(cancellationToken);

        var generationDuration = Stopwatch.GetElapsedTime(generationStart).TotalSeconds;
        _generationLatencyHistogram.Record(generationDuration);

        await publisher.PublishAsync(invoice, cancellationToken);

        return invoice;
    }

    private static IRatePlan CreateRatePlan(string ratePlanType, RatePlanOptions options) => ratePlanType switch
    {
        "Flat" => new FlatRateRatePlan(options.FlatRatePerKwh),
        "Tiered" => new TieredRatePlan(options.Tiers),
        "TimeOfUse" => new TimeOfUseRatePlan(options.PeakRatePerKwh, options.OffPeakRatePerKwh, options.PeakStart, options.PeakEnd),
        _ => throw new ArgumentOutOfRangeException(nameof(ratePlanType), ratePlanType, "Unknown rate plan type. Expected \"Flat\", \"Tiered\", or \"TimeOfUse\".")
    };
}
