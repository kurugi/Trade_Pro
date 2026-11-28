using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TradePro;

internal sealed partial class MainWindow
{
    private readonly Dictionary<string, Partner> partners = new(StringComparer.CurrentCultureIgnoreCase);
    private readonly Dictionary<string, int> products = new(StringComparer.CurrentCultureIgnoreCase);
    private readonly List<CashEntry> cashEntries = [];

    private void InitializeManagement()
    {
        foreach (var item in sales.SelectMany(sale => sale.Items))
            products.TryAdd(item.Product, item.Price);
        cashEntries.AddRange(sales.Where(sale => sale.Paid > 0)
            .Select(sale => new CashEntry(null, sale.Customer, sale.Number, sale.Paid, true)));
        cashEntries.AddRange(purchases.Where(purchase => purchase.Paid > 0)
            .Select(purchase => new CashEntry(null, purchase.Supplier, purchase.Number, purchase.Paid, false)));
        LoadPreferences();
    }

    private IEnumerable<string> CustomerNames() => partners.Keys
        .Concat(sales.Select(sale => sale.Customer))
        .Concat(purchases.Select(purchase => purchase.Supplier))
        .Distinct(StringComparer.CurrentCultureIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase);

    private Grid CustomerPage()
    {
        var rows = CustomerNames().Select(name =>
        {
            partners.TryGetValue(name, out var partner);
            return new PartnerRow(name, partner?.Contact ?? "", partner?.Memo ?? "",
                sales.Where(sale => sale.Customer == name).Sum(sale => sale.Balance),
                purchases.Where(purchase => purchase.Supplier == name).Sum(purchase => purchase.Balance));
        }).ToArray();
        var table = Table(rows, Column("거래처명", nameof(PartnerRow.Name), weight: 1.5),
            Column("연락처", nameof(PartnerRow.Contact)), Column("비고", nameof(PartnerRow.Memo), weight: 2),
            Column("미수금", nameof(PartnerRow.Receivable), "N0"), Column("미지급금", nameof(PartnerRow.Payable), "N0"));
        var add = ActionButton("+ 거래처 등록", Blue, () => EditPartner(null));
        var edit = ActionButton("연락처·비고 수정", Blue, () =>
        {
            if (table.SelectedItem is PartnerRow row) EditPartner(row);
        });
        edit.IsEnabled = false;
        table.SelectionChanged += (_, _) => edit.IsEnabled = table.SelectedItem is PartnerRow;
        return ManagementPage("거래처 목록", table, add, edit);
    }

    private void EditPartner(PartnerRow? existing)
    {
        var name = new TextBox { Text = existing?.Name ?? "", IsReadOnly = existing is not null };
        var contact = new TextBox { Text = existing?.Contact ?? "" };
        var memo = new TextBox { Text = existing?.Memo ?? "" };
        var saved = EditRecord(existing is null ? "거래처 등록" : "거래처 수정", "저장", () =>
        {
            var key = name.Text.Trim();
            if (key.Length == 0) return "거래처명을 입력하세요.";
            if (existing is null && CustomerNames().Contains(key, StringComparer.CurrentCultureIgnoreCase)) return "이미 등록된 거래처입니다.";
            var partner = new Partner(key, contact.Text.Trim(), memo.Text.Trim());
            if (SaveToDatabase(store => store.SavePartner(partner)) is { } issue) return issue;
            partners[key] = partner;
            return null;
        }, ("거래처명", name), ("연락처", contact), ("비고", memo));
        if (saved) ShowPage("거래처 관리", "거래처 저장 완료");
    }

    private Grid ProductPage()
    {
        var rows = products.OrderBy(pair => pair.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(pair => new ProductRow(pair.Key, pair.Value)).ToArray();
        var table = Table(rows, Column("상품명", nameof(ProductRow.Name), weight: 2), Column("기본 단가(원)", nameof(ProductRow.Price), "N0"));
        var edit = ActionButton("기본 단가 수정", Blue, () =>
        {
            if (table.SelectedItem is ProductRow row) EditProduct(row);
        });
        edit.IsEnabled = false;
        table.SelectionChanged += (_, _) => edit.IsEnabled = table.SelectedItem is ProductRow;
        return ManagementPage("상품 목록", table, ActionButton("+ 상품 등록", Blue, () => EditProduct(null)), edit);
    }

    private void EditProduct(ProductRow? existing)
    {
        var name = new TextBox { Text = existing?.Name ?? "", IsReadOnly = existing is not null };
        var price = new TextBox { Text = existing?.Price.ToString("N0") ?? "" };
        var saved = EditRecord(existing is null ? "상품 등록" : "상품 수정", "저장", () =>
        {
            var key = name.Text.Trim();
            if (key.Length == 0) return "상품명을 입력하세요.";
            if (existing is null && products.ContainsKey(key)) return "이미 등록된 상품입니다.";
            if (!TryAmount(price.Text, int.MaxValue, out var value)) return "기본 단가를 양의 정수로 입력하세요.";
            if (SaveToDatabase(store => store.SaveProduct(key, (int)value)) is { } issue) return issue;
            products[key] = (int)value;
            return null;
        }, ("상품명", name), ("기본 단가(원)", price));
        if (saved) ShowPage("상품 관리", "상품 저장 완료");
    }

    private Grid PurchasesPage() => ManagementPage("매입전표 목록", PurchaseTable(purchases),
        ActionButton("+ 매입 등록", Green, RegisterPurchase));

    private void RegisterPurchase()
    {
        var date = new DatePicker { SelectedDate = Today };
        var supplier = new ComboBox { IsEditable = true, ItemsSource = CustomerNames().ToArray() };
        var amount = new TextBox();
        var saved = EditRecord("매입전표 등록", "저장", () =>
        {
            if (date.SelectedDate is not DateTime day || day > Today) return "오늘까지의 매입일을 선택하세요.";
            var name = supplier.Text.Trim();
            if (name.Length == 0) return "공급처를 입력하세요.";
            if (!TryAmount(amount.Text, 1_000_000_000_000, out var total)) return "매입금액을 1원 이상 1조원 이하의 정수로 입력하세요.";
            name = CustomerNames().FirstOrDefault(customer => customer.Equals(name, StringComparison.CurrentCultureIgnoreCase)) ?? name;
            var purchase = new Purchase(day, name, total, 0, NextInvoiceNumber("P", purchases.Select(row => row.Number)));
            string? number = null;
            if (SaveToDatabase(store => number = store.InsertPurchase(purchase)) is { } issue) return issue;
            purchases.Add(purchase with { Number = number ?? purchase.Number });
            return null;
        }, ("매입일", date), ("공급처", supplier), ("매입금액(원)", amount));
        if (saved) ShowPage("매입 관리", "매입전표 저장 완료");
    }

    private static DataGrid PurchaseTable(IEnumerable<Purchase> rows) => Table(
        rows.OrderByDescending(row => row.Date).ThenByDescending(row => row.Number, StringComparer.Ordinal).ToArray(),
        Column("전표번호", nameof(Purchase.Number)), Column("매입일", nameof(Purchase.Date), "yyyy-MM-dd"),
        Column("공급처", nameof(Purchase.Supplier), weight: 1.5), Column("매입액", nameof(Purchase.Total), "N0"),
        Column("지급액", nameof(Purchase.Paid), "N0"), Column("미지급금", nameof(Purchase.Balance), "N0"));

    private Grid PayablesPage()
    {
        var table = PurchaseTable(purchases.Where(purchase => purchase.Balance > 0));
        var pay = ActionButton("지급 등록", Green, () =>
        {
            if (table.SelectedItem is Purchase purchase) PayPurchase(purchase);
        });
        table.SelectedIndex = table.Items.Count == 0 ? -1 : 0;
        pay.IsEnabled = table.SelectedItem is Purchase;
        table.SelectionChanged += (_, _) => pay.IsEnabled = table.SelectedItem is Purchase;
        return ManagementPage("미지급 매입전표", table, pay);
    }

    private void PayPurchase(Purchase purchase)
    {
        var input = new TextBox { Text = purchase.Balance.ToString("N0") };
        var saved = EditRecord($"{purchase.Supplier} · 지급 등록", "등록", () =>
        {
            if (!TryAmount(input.Text, purchase.Balance, out var amount)) return $"지급액은 1원 이상 {Won(purchase.Balance)} 이하여야 합니다.";
            var index = purchases.IndexOf(purchase);
            var entry = new CashEntry(Today, purchase.Supplier, purchase.Number, amount, false);
            if (SaveToDatabase(store => store.RecordCash(entry, purchase.Paid)) is { } issue) return issue;
            purchases[index] = purchase with { Paid = purchase.Paid + amount };
            cashEntries.Add(entry);
            return null;
        }, ($"지급액(원) · 잔액 {Won(purchase.Balance)}", input));
        if (saved) ShowPage("미지급금 관리", "지급 등록 완료");
    }

    private Grid CashPage(bool receipt)
    {
        var rows = cashEntries.Where(entry => entry.IsReceipt == receipt).Reverse()
            .OrderByDescending(entry => entry.Date).ToArray();
        var name = receipt ? "입금" : "출금";
        var list = Table(rows, Column($"{name}일", nameof(CashEntry.DisplayDate)), Column("거래처", nameof(CashEntry.Customer), weight: 1.5),
            Column("전표번호", nameof(CashEntry.Number)), Column($"{name}액", nameof(CashEntry.Amount), "N0"));
        return ManagementPage($"{name} 내역 · {Won(rows.Sum(entry => entry.Amount))}", list,
            ActionButton($"+ {name} 등록", Green, () => ShowPage(receipt ? "미수금 관리" : "미지급금 관리")));
    }

    private Grid LedgerPage()
    {
        var customers = new ComboBox { Width = 220, ItemsSource = CustomerNames().ToArray(), VerticalAlignment = VerticalAlignment.Center };
        var table = Table(null, Column("일자", nameof(LedgerRow.DisplayDate)), Column("구분", nameof(LedgerRow.Kind)),
            Column("전표번호", nameof(LedgerRow.Number)), Column("금액", nameof(LedgerRow.Amount), "N0"));
        var summary = Label("", 14, true);
        summary.Margin = new Thickness(16, 0, 0, 0);
        var filter = new StackPanel { Orientation = Orientation.Horizontal };
        AddField(filter, "거래처", customers);
        filter.Children.Add(summary);
        customers.SelectionChanged += (_, _) =>
        {
            if (customers.SelectedItem is not string customer) return;
            var customerSales = sales.Where(sale => sale.Customer == customer).ToArray();
            var customerPurchases = purchases.Where(purchase => purchase.Supplier == customer).ToArray();
            table.ItemsSource = customerSales.Select(sale => new LedgerRow(sale.Date, "매출", sale.Number, sale.Total))
                .Concat(customerPurchases.Select(purchase => new LedgerRow(purchase.Date, "매입", purchase.Number, purchase.Total)))
                .Concat(cashEntries.Where(entry => entry.Customer == customer)
                    .Select(entry => new LedgerRow(entry.Date, entry.IsReceipt ? "입금" : "출금", entry.Number, entry.Amount)))
                .OrderByDescending(row => row.Date).ThenBy(row => row.Kind).ToArray();
            summary.Text = $"미수금 {Won(customerSales.Sum(sale => sale.Balance))}    미지급금 {Won(customerPurchases.Sum(purchase => purchase.Balance))}";
        };
        if (customers.Items.Count > 0) customers.SelectedIndex = 0;
        var page = new Grid();
        Rows(page, 44, 12, -1);
        Put(page, filter, 0, 0);
        Put(page, Card("거래 및 결제 내역", table), 2, 0);
        return page;
    }

    private Grid StatisticsPage()
    {
        var table = Table(null, Column("월", nameof(StatisticsRow.Month)), Column("매출액", nameof(StatisticsRow.Sales), "N0"),
            Column("매입액", nameof(StatisticsRow.Purchases), "N0"), Column("매출·매입 차액", nameof(StatisticsRow.Difference), "N0"),
            Column("입금액", nameof(StatisticsRow.Receipts), "N0"), Column("출금액", nameof(StatisticsRow.Payments), "N0"));
        var years = sales.Select(sale => sale.Date.Year).Concat(purchases.Select(purchase => purchase.Date.Year))
            .Concat(cashEntries.Where(entry => entry.Date.HasValue).Select(entry => entry.Date!.Value.Year))
            .Append(Today.Year).Distinct().OrderDescending().ToArray();
        var select = new ComboBox { ItemsSource = years, Width = 120, VerticalAlignment = VerticalAlignment.Center };
        select.SelectionChanged += (_, _) =>
        {
            if (select.SelectedItem is not int year) return;
            table.ItemsSource = Enumerable.Range(1, 12).Select(month =>
            {
                var date = new DateTime(year, month, 1);
                var totals = MonthlyTotals(date);
                var entries = cashEntries.Where(entry => entry.Date is DateTime day && SameMonth(day, date)).ToArray();
                return new StatisticsRow($"{month}월", totals.Sales, totals.Purchases,
                    entries.Where(entry => entry.IsReceipt).Sum(entry => entry.Amount), entries.Where(entry => !entry.IsReceipt).Sum(entry => entry.Amount));
            }).ToArray();
        };
        select.SelectedItem = Today.Year;
        var page = new Grid();
        Rows(page, 44, 12, -1);
        var filter = new StackPanel { Orientation = Orientation.Horizontal };
        AddField(filter, "조회 연도", select);
        Put(page, filter, 0, 0);
        Put(page, Card("월별 매입·매출 및 입출금 집계", table), 2, 0);
        return page;
    }

    private static string NextInvoiceNumber(string prefix, IEnumerable<string> numbers)
    {
        var used = numbers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sequence = 1001 + used.Count;
        while (used.Contains($"{prefix}-{sequence}")) sequence++;
        return $"{prefix}-{sequence}";
    }

    private static Grid ManagementPage(string title, DataGrid table, params Button[] actions)
    {
        var page = new Grid();
        Rows(page, 44, 12, -1);
        Put(page, Card(title, table), 2, 0);
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var action in actions)
        {
            action.Margin = new Thickness(0, 0, 8, 0);
            toolbar.Children.Add(action);
        }
        Put(page, toolbar, 0, 0);
        return page;
    }

    private bool EditRecord(string title, string submit, Func<string?> save, params (string Label, Control Field)[] fields)
    {
        var dialog = new Window
        {
            Title = title, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 430, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = FontFamily, FontSize = FontSize, Background = BackgroundBrush
        };
        var form = new StackPanel { Margin = new Thickness(18) };
        foreach (var (caption, field) in fields)
        {
            field.MinHeight = 30;
            var group = Input(caption, field);
            group.Margin = new Thickness(0, 0, 0, 10);
            form.Children.Add(group);
        }
        var error = Label("", 13, color: Red);
        error.TextWrapping = TextWrapping.Wrap;
        form.Children.Add(error);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0)
        };
        var cancel = ActionButton("취소", Slate, () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        var confirm = ActionButton(submit, Blue, () =>
        {
            var result = save();
            if (result is null) dialog.DialogResult = true;
            else error.Text = result;
        });
        confirm.Margin = new Thickness(8, 0, 0, 0);
        confirm.IsDefault = true;
        buttons.Children.Add(confirm);
        form.Children.Add(buttons);
        dialog.Content = form;
        return dialog.ShowDialog() == true;
    }

    private static bool TryAmount(string text, long maximum, out long value) =>
        long.TryParse(text, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out value) &&
        value > 0 && value <= maximum;

    private sealed record Partner(string Name, string Contact, string Memo);
    private sealed record PartnerRow(string Name, string Contact, string Memo, long Receivable, long Payable);
    private sealed record ProductRow(string Name, int Price);

    private sealed record CashEntry(DateTime? Date, string Customer, string Number, long Amount, bool IsReceipt)
    {
        public string DisplayDate => Date?.ToString("yyyy-MM-dd") ?? "기초 잔액";
    }

    private sealed record LedgerRow(DateTime? Date, string Kind, string Number, long Amount)
    {
        public string DisplayDate => Date?.ToString("yyyy-MM-dd") ?? "기초 잔액";
    }

    private sealed record StatisticsRow(string Month, long Sales, long Purchases, long Receipts, long Payments)
    {
        public long Difference => Sales - Purchases;
    }
}
