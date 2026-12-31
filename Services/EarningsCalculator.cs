using System.Text.RegularExpressions;

namespace HouseofTutorAPI.Services;

/// <summary>
/// Pure earnings rules (no database access).
///
/// * A completed class is a Request row with status "Complete" that has not been
///   superseded by a reschedule row (same rule as course billing).
/// * Student_Course_Fee.total_fee is authoritative for billed classes; it is split
///   across them by duration. Completed classes not yet billed are valued at
///   duration x Tutor_Course_Rate.
/// * Payments are recorded per course fee, not per class, so accepted money is
///   applied to the oldest classes first.
/// * The platform takes no commission: net earnings = gross amount.
/// </summary>
public static class EarningsCalculator
{
    public const string Pending = "Pending";
    public const string Processing = "Processing";
    public const string Paid = "Paid";
    public const string Failed = "Failed";

    public static readonly string[] Granularities = { "daily", "weekly", "monthly", "yearly" };

    public static string TransactionId(int paymentId) => $"TXN-{paymentId:D6}";

    /// <summary>Maps the existing payment_status / legacy tutor_status columns.</summary>
    public static string PaymentState(string? paymentStatus, string? tutorStatus)
    {
        if (Is(paymentStatus, "Accepted") || Is(tutorStatus, "Received")) return Paid;
        if (Is(paymentStatus, "Rejected") || Is(tutorStatus, "NotReceived")) return Failed;
        return Processing;
    }

    public static int DurationMinutes(string? timeRange)
    {
        if (string.IsNullOrWhiteSpace(timeRange)) return 0;
        // "Fri, 10:00-11:00 a.m." -> "10:00-11:00 am"
        var text = Regex.Replace(timeRange.Trim(), @"^(mon|tue|wed|thu|fri|sat|sun)[a-z]*[,\s]+", "",
            RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"([ap])\s*\.\s*m\s*\.?", "$1m", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\s+(to|till)\s+", "-", RegexOptions.IgnoreCase);
        return Scheduling.TryRange(text, out var from, out var to) ? (int)(to - from).TotalMinutes : 0;
    }

    public static Ledger Build(
        IReadOnlyCollection<ClassRecord> classes,
        IReadOnlyCollection<FeeRecord> fees,
        IReadOnlyCollection<PaymentRecord> payments,
        IReadOnlyCollection<RateRecord> rates)
    {
        // A reschedule that was rejected or withdrawn did not replace the class.
        var superseded = classes
            .Where(c => c.ParentRequestId != null
                        && !Is(c.Status, "Rejected") && !Is(c.Status, "Cancelled") && !Is(c.Status, "Expired"))
            .Select(c => c.ParentRequestId!.Value).ToHashSet();
        var completed = classes
            .Where(c => Is(c.Status, "Complete") && !superseded.Contains(c.RequestId))
            .ToLookup(c => new Key(c.TutorId, c.StudentId, c.CourseId));
        // One fee per enrolment, so a student who took the course twice has two.
        var feesByKey = fees.ToLookup(f => new Key(f.TutorId, f.StudentId, f.CourseId));
        var paymentsByFee = payments.ToLookup(p => p.FeeId);
        var rateByKey = rates.GroupBy(r => (r.TutorId, r.CourseId))
            .ToDictionary(g => g.Key, g => g.First().HourlyRate);

        var ledger = new Ledger();
        foreach (var key in completed.Select(g => g.Key).Union(feesByKey.Select(g => g.Key)))
        {
            // Classes not on any fee yet. Each fee below takes its own out.
            var open = completed[key].OrderBy(c => c.ClassDate).ThenBy(c => c.RequestId).ToList();
            var rate = rateByKey.GetValueOrDefault((key.TutorId, key.CourseId));

            // Fees that name their enrolment first, so older ones cannot take their classes.
            var keyFees = feesByKey[key].OrderBy(f => !f.IsGroupFee).ThenBy(f => f.RequestGroupId == null)
                .ThenBy(f => f.FeeId).ToList();
            var lastCourseFee = keyFees.LastOrDefault(f => !f.IsGroupFee);
            foreach (var fee in keyFees)
            {
                // A group fee is one amount; its classes are not booked classes of this student.
                var billed = fee.IsGroupFee ? new List<ClassRecord>()
                    : fee.RequestGroupId != null
                    ? open.Where(c => c.RequestGroupId == fee.RequestGroupId).ToList()
                    : BilledByDate(open, fee);
                open = open.Except(billed).ToList();

                var lines = new List<EarningLine>();
                if (billed.Count > 0)
                {
                    var amounts = Split(fee.TotalFee, billed.Select(c => (int)Math.Round(DurationMinutes(c.Time) * c.Factor)).ToList());
                    for (var i = 0; i < billed.Count; i++)
                        lines.Add(Line(key, fee.FeeId, billed[i], amounts[i], true));
                }
                else if (fee.TotalFee > 0)
                {
                    // Money billed with no completed class rows: shown, but not counted as a class.
                    lines.Add(new EarningLine
                    {
                        TutorId = key.TutorId,
                        StudentId = key.StudentId,
                        CourseId = key.CourseId,
                        FeeId = fee.FeeId,
                        Amount = fee.TotalFee,
                        IsBilled = true,
                        ClassDate = fee.CreatedDate is DateTime fd ? DateOnly.FromDateTime(fd) : null
                    });
                }

                // Classes held but not billed yet share the payments of the latest fee.
                if (fee == lastCourseFee) lines.AddRange(Unbilled(open, fee.FeeId));
                lines = lines.OrderBy(l => l.ClassDate).ThenBy(l => l.RequestId).ToList();
                ledger.Lines.AddRange(lines);
                Allocate(ledger, key, lines, paymentsByFee[fee.FeeId].ToList());
            }

            if (lastCourseFee == null) ledger.Lines.AddRange(Unbilled(open, null));

            IEnumerable<EarningLine> Unbilled(List<ClassRecord> rows, int? feeId) => rows
                .Select(c => Line(key, feeId, c, Money(DurationMinutes(c.Time) / 60m * (c.AgreedRate ?? rate) * c.Factor), false));
        }

        foreach (var line in ledger.Lines.Where(l => l.Status == null!)) line.Status = Pending;
        return ledger;
    }
    /// <summary>Classes of a fee saved before fees named their enrolment.</summary>
    private static List<ClassRecord> BilledByDate(List<ClassRecord> open, FeeRecord fee)
    {
        // Classes held after the fee was written belong to a later series.
        var cutoff = fee.CreatedDate is DateTime d ? DateOnly.FromDateTime(d).AddDays(1) : DateOnly.MaxValue;
        var billed = open.Where(c => c.ClassDate == null || c.ClassDate <= cutoff).ToList();
        if (billed.Count == 0) billed = open.ToList();
        if (billed.Count == 0) return billed;
        var group = billed[^1].RequestGroupId;
        return billed.Where(c => c.RequestGroupId == group).ToList();
    }

    private static void Allocate(Ledger ledger, Key key, List<EarningLine> lines, List<PaymentRecord> payments)
    {
        var ordered = payments.OrderBy(p => p.PaymentDate).ThenBy(p => p.PaymentId).ToList();
        var transactions = ordered.ToDictionary(p => p.PaymentId, p => new Transaction
        {
            Payment = p,
            TutorId = key.TutorId,
            StudentId = key.StudentId,
            CourseId = key.CourseId,
            Status = PaymentState(p.PaymentStatus, p.TutorStatus),
            Amount = p.Amount
        });

        foreach (var payment in ordered.Where(p => transactions[p.PaymentId].Status == Paid))
        {
            var left = payment.Amount;
            foreach (var line in lines)
            {
                if (left <= 0) break;
                var use = Math.Min(left, line.Amount - line.PaidAmount);
                if (use <= 0) continue;
                line.PaidAmount += use;
                left -= use;
                transactions[payment.PaymentId].Cover(line.ClassDate);
                if (line.PaidAmount >= line.Amount)
                    line.PaymentDate = payment.ReviewedDate ?? payment.PaymentDate;
            }
        }

        // Submitted money awaiting confirmation.
        var waiting = lines.ToDictionary(l => l, l => l.Amount - l.PaidAmount);
        var processing = new Dictionary<EarningLine, decimal>();
        foreach (var payment in ordered.Where(p => transactions[p.PaymentId].Status == Processing))
        {
            var left = payment.Amount;
            foreach (var line in lines)
            {
                if (left <= 0) break;
                var use = Math.Min(left, waiting[line]);
                if (use <= 0) continue;
                waiting[line] -= use;
                processing[line] = processing.GetValueOrDefault(line) + use;
                left -= use;
                transactions[payment.PaymentId].Cover(line.ClassDate);
            }
        }

        // A rejected payment marks classes as Failed only while it is the latest attempt.
        var latest = ordered.LastOrDefault();
        var failedLeft = latest != null && transactions[latest.PaymentId].Status == Failed ? latest.Amount : 0;

        foreach (var line in lines)
        {
            line.ProcessingAmount = processing.GetValueOrDefault(line);
            var outstanding = line.Amount - line.PaidAmount;
            if (line.Amount > 0 && outstanding <= 0) line.Status = Paid;
            else if (outstanding > 0 && line.ProcessingAmount >= outstanding) line.Status = Processing;
            else if (outstanding > 0 && failedLeft > 0)
            {
                line.Status = Failed;
                transactions[latest!.PaymentId].Cover(line.ClassDate);
                failedLeft -= outstanding;
            }
            else line.Status = Pending;
        }

        ledger.Transactions.AddRange(transactions.Values);
    }

    /// <summary>Splits a total by weight to the cent; parts always add up to the total.</summary>
    public static List<decimal> Split(decimal total, List<int> weights)
    {
        if (weights.Sum() == 0) weights = weights.Select(_ => 1).ToList();
        decimal sum = weights.Sum(), running = 0, assigned = 0;
        var parts = new List<decimal>(weights.Count);
        foreach (var weight in weights)
        {
            running += weight;
            var upTo = Money(total * running / sum);
            parts.Add(upTo - assigned);
            assigned = upTo;
        }
        return parts;
    }

    private static EarningLine Line(Key key, int? feeId, ClassRecord c, decimal amount, bool billed) => new()
    {
        TutorId = key.TutorId,
        StudentId = key.StudentId,
        CourseId = key.CourseId,
        FeeId = feeId,
        RequestId = c.RequestId,
        ClassDate = c.ClassDate,
        ClassTime = c.Time,
        DurationMinutes = DurationMinutes(c.Time),
        Amount = amount,
        IsBilled = billed
    };

    public static Totals Summarise(IEnumerable<EarningLine> lines)
    {
        var list = lines.ToList();
        var classes = list.Where(l => l.RequestId != null).ToList();
        var total = list.Sum(l => l.Amount);
        var received = list.Sum(l => l.PaidAmount);
        return new Totals(total, received, total - received, list.Sum(l => l.ProcessingAmount),
            list.Where(l => !l.IsBilled).Sum(l => l.Amount - l.PaidAmount), classes.Count,
            classes.Count == 0 ? 0 : Money(classes.Sum(l => l.Amount) / classes.Count));
    }

    public static DateOnly BucketStart(DateOnly date, string granularity) => granularity switch
    {
        "daily" => date,
        "weekly" => date.AddDays(-(((int)date.DayOfWeek + 6) % 7)),
        "yearly" => new DateOnly(date.Year, 1, 1),
        _ => new DateOnly(date.Year, date.Month, 1)
    };

    private static DateOnly Next(DateOnly start, string granularity) => granularity switch
    {
        "daily" => start.AddDays(1),
        "weekly" => start.AddDays(7),
        "yearly" => start.AddYears(1),
        _ => start.AddMonths(1)
    };

    /// <summary>
    /// Time series with empty periods filled in. Earned / paid / pending are grouped
    /// by class date; "received" is money confirmed within the period.
    /// </summary>
    public static List<Bucket> Series(IEnumerable<EarningLine> lines, IEnumerable<Transaction> transactions,
        string granularity, DateOnly from, DateOnly to)
    {
        var earned = lines.Where(l => l.ClassDate >= from && l.ClassDate <= to)
            .ToLookup(l => BucketStart(l.ClassDate!.Value, granularity));
        var received = transactions.Where(t => t.Status == Paid && t.ReceivedDate >= from && t.ReceivedDate <= to)
            .ToLookup(t => BucketStart(t.ReceivedDate, granularity));
        var buckets = new List<Bucket>();
        for (var start = BucketStart(from, granularity); start <= to && buckets.Count < 400; start = Next(start, granularity))
        {
            var rows = earned[start].ToList();
            var total = rows.Sum(l => l.Amount);
            var paid = rows.Sum(l => l.PaidAmount);
            buckets.Add(new Bucket(start, total, paid, total - paid, received[start].Sum(t => t.Amount),
                rows.Count(l => l.RequestId != null)));
        }
        return buckets;
    }

    public static decimal Money(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    private static bool Is(string? value, string expected) =>
        string.Equals(value?.Trim(), expected, StringComparison.OrdinalIgnoreCase);

    private readonly record struct Key(int TutorId, int StudentId, int CourseId);
}

public sealed record ClassRecord(int RequestId, int TutorId, int StudentId, int CourseId, int? RequestGroupId,
    DateOnly? ClassDate, string? Time, string? Status, int? ParentRequestId)
{
    /// <summary>The rate agreed for the booking of this class; null = use the tutor's current rate.</summary>
    public decimal? AgreedRate { get; init; }

    /// <summary>Below 1 when a late class is charged at the adjusted fee.</summary>
    public decimal Factor { get; init; } = 1m;
}

public sealed record FeeRecord(int FeeId, int TutorId, int StudentId, int CourseId, decimal TotalFee, DateTime? CreatedDate,
    int? RequestGroupId = null, bool IsGroupFee = false);

/// <summary>ReviewedDate is already converted to Pakistan time.</summary>
public sealed record PaymentRecord(int PaymentId, int FeeId, decimal Amount, DateTime? PaymentDate,
    DateTime? ReviewedDate, string? PaymentStatus, string? TutorStatus, string? PaymentType = null,
    string? Reference = null, string? Method = null, string? BankName = null, string? RejectionReason = null);

public sealed record RateRecord(int TutorId, int CourseId, decimal HourlyRate);

public sealed class EarningLine
{
    public int TutorId { get; init; }
    public int StudentId { get; init; }
    public int CourseId { get; init; }
    public int? FeeId { get; init; }
    public int? RequestId { get; init; }
    public DateOnly? ClassDate { get; init; }
    public string? ClassTime { get; init; }
    public int DurationMinutes { get; init; }
    public decimal Amount { get; init; }
    public bool IsBilled { get; init; }
    public decimal PaidAmount { get; set; }
    public decimal ProcessingAmount { get; set; }
    public string Status { get; set; } = null!;
    public DateTime? PaymentDate { get; set; }
}

public sealed class Transaction
{
    public PaymentRecord Payment { get; init; } = null!;
    public int TutorId { get; init; }
    public int StudentId { get; init; }
    public int CourseId { get; init; }
    public string Status { get; init; } = null!;
    public decimal Amount { get; init; }
    public DateOnly? FirstClassDate { get; private set; }
    public DateOnly? LastClassDate { get; private set; }

    public DateOnly Date => DateOnly.FromDateTime(Payment.PaymentDate ?? DateTime.MinValue);
    public DateOnly ReceivedDate => DateOnly.FromDateTime(Payment.ReviewedDate ?? Payment.PaymentDate ?? DateTime.MinValue);

    public void Cover(DateOnly? date)
    {
        if (date == null) return;
        if (FirstClassDate == null || date < FirstClassDate) FirstClassDate = date;
        if (LastClassDate == null || date > LastClassDate) LastClassDate = date;
    }
}

public sealed class Ledger
{
    public List<EarningLine> Lines { get; } = new();
    public List<Transaction> Transactions { get; } = new();
}

public sealed record Totals(decimal TotalEarnings, decimal Received, decimal Pending, decimal Processing,
    decimal NotYetBilled, int CompletedClasses, decimal AveragePerClass);

public sealed record Bucket(DateOnly Start, decimal Earned, decimal Paid, decimal Pending, decimal Received, int Classes);
