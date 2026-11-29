using System.Collections.ObjectModel;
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
        var saved = EditRecord(this, existing is null ? "거래처 등록" : "거래처 수정", "저장", () =>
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
        void Edit(ProductRow? row)
        {
            if (EditProduct(this, row) is not null) ShowPage("상품 관리", "상품 저장 완료");
        }
        var edit = ActionButton("기본 단가 수정", Blue, () =>
        {
            if (table.SelectedItem is ProductRow row) Edit(row);
        });
        edit.IsEnabled = false;
        table.SelectionChanged += (_, _) => edit.IsEnabled = table.SelectedItem is ProductRow;
        return ManagementPage("상품 목록", table, ActionButton("+ 상품 등록", Blue, () => Edit(null)), edit);
    }

    private string? EditProduct(Window owner, ProductRow? existing)
    {
        var name = new TextBox { Text = existing?.Name ?? "", IsReadOnly = existing is not null };
        var price = new TextBox { Style = AmountInputStyle, Text = existing is null ? "" : FormatAmount(existing.Price) };
        var saved = EditRecord(owner, existing is null ? "상품 등록" : "상품 수정", "저장", () =>
        {
            var key = name.Text.Trim();
            if (key.Length == 0) return "상품명을 입력하세요.";
            if (existing is null && products.ContainsKey(key)) return "이미 등록된 상품입니다.";
            if (!TryAmount(price.Text, int.MaxValue, out var value)) return "기본 단가를 양의 정수로 입력하세요.";
            if (SaveToDatabase(store => store.SaveProduct(key, (int)value, update: existing is not null)) is { } issue) return issue;
            products[key] = (int)value;
            return null;
        }, ("상품명", name), ("기본 단가(원)", price));
        return saved ? name.Text.Trim() : null;
    }

    private Grid PurchasesPage(string? selectedNumber)
    {
        var page = new Grid();
        Rows(page, 44, 12, -3, 12, -2);
        var add = ActionButton("+ 매입 등록", Green, RegisterPurchase);
        add.HorizontalAlignment = HorizontalAlignment.Left;
        add.VerticalAlignment = VerticalAlignment.Center;
        Put(page, add, 0, 0);

        var list = PurchaseTable(purchases);
        var details = ItemGrid("금액");
        var empty = Label("등록된 상품이 없습니다.", 13, color: Slate);
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        empty.IsHitTestVisible = false;
        var detailPanel = new Grid();
        detailPanel.Children.Add(details);
        detailPanel.Children.Add(empty);
        list.SelectionChanged += (_, _) =>
        {
            var items = (list.SelectedItem as Purchase)?.Items;
            details.ItemsSource = items;
            empty.Visibility = items is { Length: > 0 } ? Visibility.Collapsed : Visibility.Visible;
        };
        var entries = list.Items.OfType<Purchase>();
        list.SelectedItem = entries.FirstOrDefault(row => row.Number == selectedNumber) ?? entries.FirstOrDefault();
        if (list.SelectedItem is Purchase selected) list.ScrollIntoView(selected);
        Put(page, Card("매입전표 목록", list), 2, 0);
        Put(page, Card("상품 상세", detailPanel), 4, 0);
        return page;
    }

    private void RegisterPurchase()
    {
        const long maximumTotal = 1_000_000_000_000;
        var dialog = new Window
        {
            Owner = this, Title = "매입전표 등록", Width = 760, Height = 530, MinWidth = 640, MinHeight = 470,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Background = BackgroundBrush, FontFamily = FontFamily, FontSize = FontSize, Foreground = Navy
        };
        var page = new DockPanel { Margin = new Thickness(16) };
        var fields = new Grid();
        Columns(fields, -1, -2);
        var date = new DatePicker { SelectedDate = Today, MinHeight = 30 };
        var supplier = new ComboBox { IsEditable = true, ItemsSource = CustomerNames().ToArray(), MinHeight = 30 };
        Put(fields, Input("매입일", date), 0, 0);
        Put(fields, Input("공급처", supplier), 0, 1);
        var header = Card("전표 기본 정보", fields);
        header.Margin = new Thickness(0, 0, 0, 12);
        DockPanel.SetDock(header, Dock.Top);
        page.Children.Add(header);

        var amount = new TextBox { Style = AmountInputStyle, MinHeight = 30 };
        var directAmount = Input("매입금액(원)", amount);
        var calculated = new Grid();
        var totalLabel = AmountBox(calculated, 0, "매입 합계", Blue);
        var amounts = new Grid { VerticalAlignment = VerticalAlignment.Center };
        Columns(amounts, -1.1, -1, -1.15);
        Put(amounts, directAmount, 0, 0);
        Put(amounts, calculated, 0, 0);
        var payment = new PaymentInput("지급금액 (원)", "전액 지급");
        Put(amounts, payment, 0, 1);
        var balanceLabel = AmountBox(amounts, 2, "미지급금", Red);
        var lines = new ObservableCollection<DraftLine> { new() };

        void UpdateBalance() => balanceLabel.Text = payment.Balance is long balance ? Won(balance) : "—";
        void UpdateAmounts()
        {
            var hasItems = lines.Any(line => !line.Empty);
            directAmount.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
            calculated.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;

            var subtotal = lines.Sum(line => (decimal)line.Supply);
            totalLabel.Text = $"{subtotal:N0}원";
            long? total = hasItems
                ? (subtotal <= maximumTotal ? (long)subtotal : null)
                : (TryAmount(amount.Text, maximumTotal, out var directTotal) ? directTotal : null);
            payment.SetTotal(total);
            UpdateBalance();
        }
        amount.TextChanged += (_, _) => UpdateAmounts();
        payment.Changed += UpdateBalance;
        var (editor, list) = CreateItemEditor(dialog, lines, "금액", UpdateAmounts);

        string? savedNumber = null;
        string? SavePurchase()
        {
            if (date.SelectedDate is not DateTime day || day > Today) return "오늘까지의 매입일을 선택하세요.";
            var name = supplier.Text.Trim();
            if (name.Length == 0) return "공급처를 입력하세요.";
            var entered = lines.Where(line => !line.Empty).ToArray();
            if (entered.Any(line => string.IsNullOrWhiteSpace(line.Product) || line.Supply == 0))
                return "상품명, 수량(1~1,000,000), 양수 정수 단가를 입력하세요.";

            var items = entered.Select(line => line.ToItem()).ToArray();
            long total;
            if (items.Length == 0)
            {
                if (!TryAmount(amount.Text, maximumTotal, out total)) return "매입금액을 1원 이상 1조원 이하의 정수로 입력하세요.";
            }
            else
            {
                var subtotal = items.Sum(item => (decimal)item.Supply);
                if (subtotal > maximumTotal) return "상품 합계는 1조원 이하여야 합니다.";
                total = (long)subtotal;
            }
            payment.SetTotal(total);
            if (payment.Amount is not long paid)
            {
                payment.FocusAmount();
                return $"지급금액은 0원 이상 {Won(total)} 이하의 정수로 입력하세요.";
            }
            name = CustomerNames().FirstOrDefault(customer => customer.Equals(name, StringComparison.CurrentCultureIgnoreCase)) ?? name;
            var registeredAt = DateTime.Now;
            var purchase = new Purchase(day, name, total, paid, NextInvoiceNumber("P", purchases.Select(row => row.Number))) { Items = items };
            Purchase? saved = null;
            CashEntry? recordedPayment = null;
            if (SaveToDatabase(store => (saved, recordedPayment) = store.InsertPurchase(purchase, registeredAt)) is { } issue) return issue;
            saved ??= purchase with
            {
                VoucherNumber = NextVoucherNumber(VoucherStem("P", registeredAt), purchases.Select(row => row.DisplayNumber))
            };
            savedNumber = saved.Number;
            purchases.Add(saved);
            if (paid > 0)
                cashEntries.Add(recordedPayment ?? NumberLocalCash(new CashEntry(registeredAt.Date, name, saved.Number, paid, false), registeredAt));
            return null;
        }

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        var message = Label("", 13, color: Red);
        message.TextWrapping = TextWrapping.Wrap;
        footer.Children.Add(message);
        var commands = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        var cancel = ActionButton("취소", Slate, () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        var save = ActionButton("저장", Blue, () =>
        {
            if (!list.CommitEdit(DataGridEditingUnit.Cell, true) || !list.CommitEdit(DataGridEditingUnit.Row, true)) return;
            if (SavePurchase() is { } issue) message.Text = issue;
            else dialog.DialogResult = true;
        });
        save.IsDefault = true;
        save.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(save);
        DockPanel.SetDock(buttons, Dock.Right);
        commands.Children.Add(buttons);
        commands.Children.Add(amounts);
        footer.Children.Add(commands);
        DockPanel.SetDock(footer, Dock.Bottom);
        page.Children.Add(footer);
        page.Children.Add(editor);
        dialog.Content = page;

        if (dialog.ShowDialog() == true) ShowPage("매입 관리", "매입전표 저장 완료", savedNumber);
    }

    private static DataGrid PurchaseTable(IEnumerable<Purchase> rows, bool payables = false) => Table(
        rows.OrderByDescending(row => row.Date).ThenByDescending(row => row.Number, StringComparer.Ordinal).ToArray(),
        Column("전표번호", payables ? nameof(Purchase.PayableNumber) : nameof(Purchase.DisplayNumber)),
        Column("매입일", nameof(Purchase.Date), "yyyy-MM-dd"),
        Column("공급처", nameof(Purchase.Supplier), weight: 1.5), Column("매입액", nameof(Purchase.Total), "N0"),
        Column("지급액", nameof(Purchase.Paid), "N0"), Column("미지급금", nameof(Purchase.Balance), "N0"));

    private Grid PayablesPage()
    {
        var table = PurchaseTable(purchases.Where(purchase => purchase.Balance > 0), payables: true);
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
        var input = new TextBox { Style = AmountInputStyle, Text = FormatAmount(purchase.Balance) };
        var saved = EditRecord(this, $"{purchase.Supplier} · 지급 등록", "등록", () =>
        {
            if (!TryAmount(input.Text, purchase.Balance, out var amount)) return $"지급액은 1원 이상 {Won(purchase.Balance)} 이하여야 합니다.";
            var index = purchases.IndexOf(purchase);
            var registeredAt = DateTime.Now;
            var entry = new CashEntry(registeredAt.Date, purchase.Supplier, purchase.Number, amount, false);
            CashEntry? saved = null;
            if (SaveToDatabase(store => saved = store.RecordCash(entry, purchase.Paid, registeredAt)) is { } issue) return issue;
            purchases[index] = purchase with { Paid = purchase.Paid + amount };
            cashEntries.Add(saved ?? NumberLocalCash(entry, registeredAt));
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
            Column("전표번호", nameof(CashEntry.DisplayNumber)), Column($"{name}액", nameof(CashEntry.Amount), "N0"));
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
        var toolbar = new DockPanel();
        var filter = new StackPanel { Orientation = Orientation.Horizontal };
        AddField(filter, "거래처", customers);
        filter.Children.Add(summary);
        void Refresh()
        {
            if (customers.SelectedItem is not string customer) return;
            var customerSales = sales.Where(sale => sale.Customer == customer).ToArray();
            var customerPurchases = purchases.Where(purchase => purchase.Supplier == customer).ToArray();
            table.ItemsSource = customerSales.Select(sale => new LedgerRow(sale.Date, "매출", sale.DisplayNumber, sale.Total, Sale: sale))
                .Concat(customerPurchases.Select(purchase => new LedgerRow(purchase.Date, "매입", purchase.DisplayNumber, purchase.Total, Purchase: purchase)))
                .Concat(cashEntries.Where(entry => entry.Customer == customer)
                    .Select(entry => new LedgerRow(entry.Date, entry.IsReceipt ? "입금" : "출금", entry.DisplayNumber, entry.Amount, Cash: entry)))
                .OrderByDescending(row => row.Date).ThenBy(row => row.Kind).ToArray();
            summary.Text = $"미수금 {Won(customerSales.Sum(sale => sale.Balance))}    미지급금 {Won(customerPurchases.Sum(purchase => purchase.Balance))}";
        }
        var undo = ActionButton("선택 내역 실행 취소", Red, () =>
        {
            if (table.SelectedItem is not LedgerRow row) return;
            var issue = LedgerUndoIssue(row);
            if (issue is null)
            {
                var effect = row.Cash is not null
                    ? "선택한 결제 내역을 취소하고 전표 잔액을 복구합니다."
                    : "선택한 전표와 상품 내역을 삭제합니다.";
                var prompt = $"{customers.SelectedItem} · {row.Kind} · {row.Number} · {Won(row.Amount)}\n\n{effect}\n계속할까요?";
                if (MessageBox.Show(this, prompt, "원장 내역 실행 취소", MessageBoxButton.YesNo,
                        MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                issue = UndoLedgerRow(row);
            }
            if (issue is not null)
            {
                MessageBox.Show(this, issue, "원장 내역 실행 취소", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            Refresh();
            status.Text = $"{row.Number} · {row.Kind} 취소 완료";
        });
        undo.IsEnabled = false;
        undo.VerticalAlignment = VerticalAlignment.Center;
        table.SelectionChanged += (_, _) => undo.IsEnabled = table.SelectedItem is LedgerRow;
        customers.SelectionChanged += (_, _) => Refresh();
        DockPanel.SetDock(undo, Dock.Right);
        toolbar.Children.Add(undo);
        toolbar.Children.Add(filter);
        if (customers.Items.Count > 0) customers.SelectedIndex = 0;
        var page = new Grid();
        Rows(page, 44, 12, -1);
        Put(page, toolbar, 0, 0);
        Put(page, Card("거래 및 결제 내역", table), 2, 0);
        return page;
    }

    private static string? LedgerUndoIssue(LedgerRow row)
    {
        if (row.Cash is { Date: null }) return "기초 잔액은 개별 입출금 내역과 날짜를 확인할 수 없어 취소할 수 없습니다.";
        if (row.Sale is { Paid: > 0 } || row.Purchase is { Paid: > 0 })
            return "이 전표의 입금 또는 출금 내역을 먼저 취소하세요.";
        return null;
    }

    private string? UndoLedgerRow(LedgerRow row)
    {
        if (LedgerUndoIssue(row) is { } issue) return issue;
        if (row.Cash is CashEntry entry) return UndoLedgerCash(entry);
        if ((row.Sale is Sale sale && sales.Contains(sale)) ||
            (row.Purchase is Purchase purchase && purchases.Contains(purchase)))
        {
            if (SaveToDatabase(store => store.UndoInvoice(row)) is { } error) return error;
            if (row.Sale is not null) sales.Remove(row.Sale);
            else purchases.Remove(row.Purchase!);
            return null;
        }
        return "취소할 전표가 변경되었습니다. 원장을 다시 조회하세요.";
    }

    private string? UndoLedgerCash(CashEntry entry)
    {
        var cashIndex = cashEntries.FindIndex(row => ReferenceEquals(row, entry));
        if (cashIndex < 0) return "취소할 입출금 내역이 변경되었습니다. 원장을 다시 조회하세요.";

        var sale = entry.IsReceipt ? sales.Find(row => row.Number == entry.Number && row.Customer == entry.Customer) : null;
        var purchaseIndex = entry.IsReceipt ? -1 : purchases.FindIndex(row => row.Number == entry.Number && row.Supplier == entry.Customer);
        var purchase = purchaseIndex >= 0 ? purchases[purchaseIndex] : null;
        var paid = sale?.Paid ?? purchase?.Paid;
        if (paid is not long previous || previous < entry.Amount) return "전표와 입출금 내역이 일치하지 않습니다.";
        if (SaveToDatabase(store => store.UndoCash(entry, previous)) is { } issue) return issue;

        if (sale is not null) sale.Paid -= entry.Amount;
        else purchases[purchaseIndex] = purchase! with { Paid = previous - entry.Amount };
        cashEntries.RemoveAt(cashIndex);
        return null;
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

    private static string FormatInvoiceNumber(string number, string invoicePrefix, string displayPrefix)
    {
        var originalPrefix = invoicePrefix + "-";
        var suffix = number.StartsWith(originalPrefix, StringComparison.OrdinalIgnoreCase)
            ? number[originalPrefix.Length..]
            : number;
        return $"{displayPrefix}-{suffix}";
    }

    private static string NextInvoiceNumber(string prefix, IEnumerable<string> numbers)
    {
        var used = numbers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sequence = 1001 + used.Count;
        while (used.Contains($"{prefix}-{sequence}")) sequence++;
        return $"{prefix}-{sequence}";
    }

    private static string VoucherStem(string prefix, DateTime registeredAt) =>
        prefix + "-" + registeredAt.ToString("yyMMddHHmm", CultureInfo.InvariantCulture);

    private static string NextVoucherNumber(string stem, IEnumerable<string> numbers)
    {
        var highest = 0;
        foreach (var number in numbers)
        {
            if (number == stem) highest = Math.Max(highest, 1);
            else if (number.StartsWith(stem + "-", StringComparison.Ordinal) &&
                     int.TryParse(number.AsSpan(stem.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
                highest = Math.Max(highest, sequence);
        }
        return highest == 0 ? stem : stem + "-" + checked(highest + 1).ToString("D2", CultureInfo.InvariantCulture);
    }

    private CashEntry NumberLocalCash(CashEntry entry, DateTime registeredAt)
    {
        var stem = VoucherStem(entry.IsReceipt ? "I" : "O", registeredAt);
        return entry with { VoucherNumber = NextVoucherNumber(stem, cashEntries.Select(row => row.DisplayNumber)) };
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

    private bool EditRecord(Window owner, string title, string submit, Func<string?> save, params (string Label, Control Field)[] fields)
    {
        var dialog = new Window
        {
            Title = title, Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner,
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

    private static bool TryAmount(string text, long maximum, out long value, long minimum = 1) =>
        TryParseAmount(text, out value) && value >= minimum && value <= maximum;

    private static bool TryParseAmount(string text, out long value) =>
        long.TryParse(text, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value);

    private sealed record Partner(string Name, string Contact, string Memo);
    private sealed record PartnerRow(string Name, string Contact, string Memo, long Receivable, long Payable);
    private sealed record ProductRow(string Name, int Price);

    private sealed record CashEntry(DateTime? Date, string Customer, string Number, long Amount, bool IsReceipt)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public long? Id { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? VoucherNumber { get; init; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string DisplayNumber => VoucherNumber ?? (IsReceipt
            ? FormatInvoiceNumber(Number, "S", "I")
            : FormatInvoiceNumber(Number, "P", "O"));
        public string DisplayDate => Date?.ToString("yyyy-MM-dd") ?? "기초 잔액";
    }

    private sealed record LedgerRow(DateTime? Date, string Kind, string Number, long Amount,
        Sale? Sale = null, Purchase? Purchase = null, CashEntry? Cash = null)
    {
        public string DisplayDate => Date?.ToString("yyyy-MM-dd") ?? "기초 잔액";
    }

    private sealed record StatisticsRow(string Month, long Sales, long Purchases, long Receipts, long Payments)
    {
        public long Difference => Sales - Purchases;
    }
}
