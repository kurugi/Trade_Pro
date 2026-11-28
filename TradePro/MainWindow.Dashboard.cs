using System.Windows;
using System.Windows.Media;

namespace TradePro;

internal sealed partial class MainWindow
{
    private void RefreshDashboard()
    {
        var accounts = OutstandingAccounts().ToArray();
        var outstanding = accounts.Sum(a => a.Balance);
        var overdue = accounts.Sum(a => a.Overdue);
        var unpaid = purchases.Where(p => p.Balance > 0).ToArray();
        var months = Enumerable.Range(1, Today.Month)
            .Select(month => MonthlyTotals(new DateTime(Today.Year, month, 1))).ToArray();
        var current = months[^1];
        var previous = MonthlyTotals(Today.AddMonths(-1));

        monthHeading.Text = Today.ToString("yyyy년 M월 경영 현황");
        salesAmount.Text = $"{current.Sales:N0} 원";
        salesNote.Text = MonthChange(current.Sales, previous.Sales);
        purchaseAmount.Text = $"{current.Purchases:N0} 원";
        purchaseNote.Text = MonthChange(current.Purchases, previous.Purchases);
        receivableAmount.Text = $"{outstanding:N0} 원";
        receivableNote.Text = $"연체 {Won(overdue)}";
        payableAmount.Text = $"{unpaid.Sum(p => p.Balance):N0} 원";
        payableNote.Text = $"지급 예정 {unpaid.Length:N0}건";

        UpdateMonthlyChart(months);
        UpdateReceivablesChart(outstanding, overdue);
        recentTransactionsTable.ItemsSource = sales.AsEnumerable().Reverse()
            .Select(s => new TransactionRow(s.Date, "매출", s.Customer, s.Total,
                s.Balance == 0 ? "완료" : s.Paid == 0 ? "미수" : "부분 입금"))
            .Concat(purchases.Select(p => new TransactionRow(p.Date, "매입", p.Supplier, p.Total,
                p.Balance == 0 ? "완료" : p.Paid == 0 ? "미지급" : "부분 지급")))
            .OrderByDescending(row => row.Date).Take(4).ToArray();
        receivableSummaryTable.ItemsSource = accounts
            .Select(a => new ReceivableRow(a.Customer, a.Balance, a.Overdue > 0 ? "연체" : "정상"))
            .Append(new ReceivableRow("합계", outstanding, "")).ToArray();
    }

    private MonthTotals MonthlyTotals(DateTime month) => new(
        month.Month, sales.Where(s => SameMonth(s.Date, month)).Sum(s => s.Total),
        purchases.Where(p => SameMonth(p.Date, month)).Sum(p => p.Total));

    private static string MonthChange(long current, long previous)
    {
        if (previous == 0) return "전월 거래 없음";
        var change = (current - (decimal)previous) / previous;
        return $"전월 대비 {change:+0.0%;-0.0%;0.0%}";
    }

    private void UpdateMonthlyChart(MonthTotals[] months)
    {
        const int intervals = 4;
        var maximum = months.Max(month => Math.Max(month.Sales, month.Purchases));
        var roughStep = Math.Max(maximum / (double)intervals, 1_000_000);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(roughStep)));
        var normalized = roughStep / magnitude;
        var step = (normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 5 ? 5 : 10) * magnitude;
        var ticks = new[] { axisTick0, axisTick1, axisTick2, axisTick3, axisTick4 };
        for (var i = 0; i < ticks.Length; i++)
            ticks[i].Text = $"{step * i / 1_000_000:0}백만";

        const double baseline = 201;
        const double plotHeight = 190;
        const double groupsLeft = 56;
        const double groupsWidth = 671;
        var groupWidth = groupsWidth / months.Length;
        var barWidth = Math.Min(20, groupWidth * .32);
        var axisMaximum = step * intervals;

        Geometry MakeBars(Func<MonthTotals, long> selector, double offset)
        {
            var geometry = new GeometryGroup();
            for (var index = 0; index < months.Length; index++)
            {
                var height = plotHeight * selector(months[index]) / axisMaximum;
                if (height <= 0) continue;
                var x = groupsLeft + (index + .5) * groupWidth + offset;
                geometry.Children.Add(new RectangleGeometry(new Rect(x, baseline - height, barWidth, height), 3, 3));
            }
            geometry.Freeze();
            return geometry;
        }

        monthlySalesBars.Data = MakeBars(month => month.Sales, -barWidth - 1);
        monthlyPurchaseBars.Data = MakeBars(month => month.Purchases, 1);
        monthLabels.ItemsSource = months.Select(month => $"{month.Month}월").ToArray();
    }

    private void UpdateReceivablesChart(long total, long overdue)
    {
        var regular = total - overdue;
        var percent = total > 0 ? Math.Round(100m * regular / total, MidpointRounding.AwayFromZero) : 0;
        regularPercent.Text = $"정상 미수금 {percent}%";
        overduePercent.Text = $"연체 미수금 {(total > 0 ? 100 - percent : 0)}%";
        regularAmount.Text = Won(regular);
        overdueAmount.Text = Won(overdue);
        receivableCenterAmount.Text = total >= 10_000 ? $"{total / 10_000m:#,0.##}만원" : Won(total);
        receivableCenter.ToolTip = Won(total);

        if (total == 0 || overdue == total)
            receivableRing.Stroke = total == 0 ? Line : overdueRing.Stroke;
        else
            receivableRing.ClearValue(System.Windows.Shapes.Shape.StrokeProperty);

        const double center = 75;
        var radius = center - overdueRing.StrokeThickness / 2;
        if (overdue <= 0 || overdue >= total || radius <= 0)
        {
            overdueRing.Data = Geometry.Empty;
            return;
        }

        var fraction = overdue / (double)total;
        var angle = fraction * Math.Tau;
        var arc = new StreamGeometry();
        using (var context = arc.Open())
        {
            context.BeginFigure(new Point(center, center - radius), false, false);
            var end = new Point(center + radius * Math.Sin(angle), center - radius * Math.Cos(angle));
            context.ArcTo(end, new Size(radius, radius), 0, fraction > .5, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        overdueRing.Data = arc;
    }

    private sealed record MonthTotals(int Month, long Sales, long Purchases);
    private sealed record TransactionRow(DateTime Date, string Kind, string Customer, long Amount, string Status);
    private sealed record ReceivableRow(string Customer, long Amount, string Status);
}
