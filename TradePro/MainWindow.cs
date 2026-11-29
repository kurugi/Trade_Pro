using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;

namespace TradePro;

internal sealed partial class MainWindow : Window
{
    private static readonly Brush Navy = Ink("#303e53"), Blue = Ink("#2563eb"), Green = Ink("#00966d"),
        Red = Ink("#e11f26"), BackgroundBrush = Ink("#eff4f9"),
        Slate = Ink("#60738f"), Line = Ink("#dbe3ee");
    private static readonly DateTime Today = DateTime.Today;
    private static readonly Style AmountInputStyle = CreateAmountInputStyle();
    private static readonly Style AmountCellStyle = CreateAmountInputStyle(DataGridTextColumn.DefaultEditingElementStyle);
    private readonly List<Sale> sales;
    private readonly List<Purchase> purchases;

#if TRADEPRO_BUNDLE
    internal MainWindow(BundledPostgres bundledDatabase)
#else
    public MainWindow()
#endif
    {
        InitializeComponent();
#if TRADEPRO_BUNDLE
        this.bundledDatabase = bundledDatabase;
        databaseProfile = new DatabaseProfile("127.0.0.1", bundledDatabase.Port,
            BundledPostgres.DatabaseName, BundledPostgres.Username);
        (sales, purchases) = ([], []);
#else
        (sales, purchases) = SampleData(Today);
#endif
        if (DesignerProperties.GetIsInDesignMode(this)) return;

        WindowStartupLocation = WindowStartupLocation.Manual;
        InitializeManagement();
        ApplyWindowSize();

        headerDate.Text = Today.ToString("yyyy년 M월 d일");
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        versionLabel.Text = $"Trade Pro v{version}";

        var chrome = WindowChrome.GetWindowChrome(this);
        void UpdateScale(double width, double height)
        {
            const double referenceWidth = 1536;
            const double referenceHeight = 864;
            var factor = Math.Clamp(Math.Min(width / referenceWidth, height / referenceHeight), .35, 1.35);
            shellScale.ScaleX = shellScale.ScaleY = factor;
            chrome.CaptionHeight = Math.Max(0, titleRow.Height.Value * factor - chrome.ResizeBorderThickness.Top);
        }
        UpdateScale(Width, Height);
        SizeChanged += (_, e) => UpdateScale(e.NewSize.Width, e.NewSize.Height);
        StateChanged += (_, _) => UpdateMaximizeButton();
        Loaded += OpenSavedDatabase;
        Closed += (_, _) =>
        {
            databaseClosed = true;
            database?.Dispose();
        };
        ShowPage("대시보드");
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void CloseWindow(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void ToggleMaximize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void UpdateMaximizeButton()
    {
        var maximized = WindowState == WindowState.Maximized;
        var name = maximized ? "이전 크기로 복원" : "최대화";
        maximizeButton.Content = maximized ? "\uE923" : "\uE922";
        maximizeButton.ToolTip = name;
        AutomationProperties.SetName(maximizeButton, name);
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (e.Source is Button { Content: string page }) ShowPage(page);
    }

    private void ShowPage(string name, string? notice = null, string? selection = null)
    {
        heading.Text = name;
        var dataStatus = databaseStatus;
        status.Text = notice is null ? dataStatus : $"{notice}  |  {dataStatus}";
        foreach (var button in sideMenu.Children.OfType<Button>())
        {
            if (Equals(button.Content, name))
                button.Background = Blue;
            else
                button.ClearValue(BackgroundProperty);
        }

        body.Children.Clear();
        var isDashboard = name == "대시보드";
        dashboardVoucherLegend.Visibility = isDashboard ? Visibility.Visible : Visibility.Collapsed;
        dashboard.Visibility = isDashboard ? Visibility.Visible : Visibility.Collapsed;
        body.Visibility = isDashboard ? Visibility.Collapsed : Visibility.Visible;
        if (isDashboard)
        {
            RefreshDashboard();
            return;
        }
        body.Children.Add(name switch
        {
            "거래처 관리" => CustomerPage(),
            "상품 관리" => ProductPage(),
            "매입 관리" => PurchasesPage(selection),
            "매출 관리" => SalesPage(selection),
            "입금 관리" => CashPage(receipt: true),
            "출금 관리" => CashPage(receipt: false),
            "미수금 관리" => ReceivablesPage(selection),
            "미지급금 관리" => PayablesPage(),
            "거래처별 원장" => LedgerPage(),
            "통계 및 분석" => StatisticsPage(),
            "백업 및 복원" => BackupPage(),
            "환경설정" => SettingsPage(),
            _ => throw new ArgumentException("지원하지 않는 메뉴입니다.", nameof(name))
        });
    }

    private Grid SalesPage(string? selectedNumber)
    {
        var page = new Grid();
        Rows(page, 44, 12, -3, 12, -2);
        var filter = new DockPanel();
        var add = ActionButton("+ 전표 등록", Blue, RegisterSale);
        DockPanel.SetDock(add, Dock.Right);
        filter.Children.Add(add);
        var fields = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var from = new DatePicker { Width = 124 };
        var to = new DatePicker { Width = 124 };
        var customer = new TextBox { Width = 150, Height = 30, VerticalContentAlignment = VerticalAlignment.Center };
        var paymentState = new ComboBox { Width = 100, ItemsSource = new[] { "전체", "미결제", "완납" }, SelectedIndex = 0 };
        AddField(fields, "기간", from);
        AddField(fields, "–", to);
        AddField(fields, "거래처", customer);
        AddField(fields, "상태", paymentState);
        var list = SaleGrid(Array.Empty<Sale>());
        var details = ItemGrid();
        var detailTitle = Label("상품 상세", 16, true);
        var detailPanel = new DockPanel();
        DockPanel.SetDock(detailTitle, Dock.Top);
        detailTitle.Margin = new Thickness(0, 0, 0, 8);
        detailPanel.Children.Add(detailTitle);
        detailPanel.Children.Add(details);
        list.SelectionChanged += (_, _) =>
        {
            var sale = list.SelectedItem as Sale;
            detailTitle.Text = sale is null ? "상품 상세" : $"상품 상세 · {sale.DisplayNumber} · {sale.Customer}";
            details.ItemsSource = sale?.Items;
        };

        void Search(string? number = null)
        {
            if (from.SelectedDate > to.SelectedDate)
            {
                status.Text = "조회 시작일은 종료일 이전이어야 합니다.";
                return;
            }
            var matches = sales.Where(s =>
                (from.SelectedDate is null || s.Date >= from.SelectedDate.Value) &&
                (to.SelectedDate is null || s.Date <= to.SelectedDate.Value) &&
                s.Customer.Contains(customer.Text.Trim(), StringComparison.CurrentCultureIgnoreCase) &&
                (paymentState.SelectedIndex == 0 || (paymentState.SelectedIndex == 1 ? s.Balance > 0 : s.Balance == 0)))
                .OrderByDescending(s => s.Date).ThenByDescending(s => s.Number).ToArray();
            list.ItemsSource = matches;
            list.SelectedItem = matches.FirstOrDefault(s => s.Number == number) ?? matches.FirstOrDefault();
        }

        fields.Children.Add(ActionButton("조회", Blue, () => { Search(); if (!(from.SelectedDate > to.SelectedDate)) status.Text = $"{databaseStatus} · 전표 {list.Items.Count:N0}건"; }));
        customer.KeyDown += (_, e) => { if (e.Key == Key.Enter) Search(); };
        filter.Children.Add(fields);
        Put(page, filter, 0, 0);
        Put(page, Card("매출전표 목록", list), 2, 0);
        Put(page, Surface(detailPanel), 4, 0);
        Search(selectedNumber);
        return page;
    }

    private Grid ReceivablesPage(string? selectedCustomer)
    {
        var page = new Grid();
        Columns(page, -2, 12, -3);
        var accounts = OutstandingAccounts().OrderByDescending(a => a.Balance).ToArray();
        var customers = Table(accounts, Column("거래처", "Customer", weight: 2), Column("미수금", "Balance", "N0"), Column("연체액", "Overdue", "N0"));
        Put(page, Card("거래처 미수금", customers), 0, 0);
        Put(page, new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Background = Brushes.Transparent, ResizeBehavior = GridResizeBehavior.PreviousAndNext }, 0, 1);

        var right = new Grid();
        Rows(right, 38, -1, 12, 92, 54);
        var title = Label("미결제 전표", 16, true);
        var invoices = Table(null, Column("전표번호", nameof(Sale.ReceivableNumber)), Column("매출일", "Date", "yyyy-MM-dd"),
            Column("결제기한", "Due", "yyyy-MM-dd"), Column("합계", "Total", "N0"), Column("미수금", "Balance", "N0"));
        var summary = new Grid { Background = BackgroundBrush };
        Columns(summary, -1, -1, -1);
        var invoiceTotal = AmountBox(summary, 0, "전표 합계", Navy);
        var paidTotal = AmountBox(summary, 1, "입금액", Green);
        var balanceTotal = AmountBox(summary, 2, "미수금", Red);
        var amount = new TextBox { Style = AmountInputStyle, Width = 130, Height = 34, VerticalContentAlignment = VerticalAlignment.Center };
        var payments = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        AddField(payments, "입금액 (원)", amount);
        var pay = ActionButton("입금 등록", Green, () =>
        {
            if (invoices.SelectedItem is not Sale invoice) return;
            if (!TryAmount(amount.Text, invoice.Balance, out var value))
            {
                status.Text = $"입금액은 1원 이상 {Won(invoice.Balance)} 이하여야 합니다.";
                amount.Focus();
                return;
            }
            var registeredAt = DateTime.Now;
            var entry = new CashEntry(registeredAt.Date, invoice.Customer, invoice.Number, value, true);
            CashEntry? saved = null;
            if (SaveToDatabase(store => saved = store.RecordCash(entry, invoice.Paid, registeredAt)) is { } issue)
            {
                status.Text = issue;
                return;
            }
            invoice.Paid += value;
            saved ??= NumberLocalCash(entry, registeredAt);
            cashEntries.Add(saved);
            ShowPage("미수금 관리", $"{saved.DisplayNumber} · {Won(value)} 입금 등록", invoice.Customer);
        });
        payments.Children.Add(pay);

        invoices.SelectionChanged += (_, _) =>
        {
            var invoice = invoices.SelectedItem as Sale;
            invoiceTotal.Text = Won(invoice?.Total ?? 0);
            paidTotal.Text = Won(invoice?.Paid ?? 0);
            balanceTotal.Text = Won(invoice?.Balance ?? 0);
            amount.Text = invoice is null ? "" : FormatAmount(invoice.Balance);
            amount.IsEnabled = pay.IsEnabled = invoice is not null;
        };
        customers.SelectionChanged += (_, _) =>
        {
            var account = customers.SelectedItem as Account;
            title.Text = account is null ? "미결제 전표" : $"{account.Customer} · 미결제 전표";
            invoices.ItemsSource = account is null ? null : sales.Where(s => s.Customer == account.Customer && s.Balance > 0).OrderBy(s => s.Due).ToArray();
            invoices.SelectedIndex = invoices.Items.Count > 0 ? 0 : -1;
        };
        customers.SelectedItem = accounts.FirstOrDefault(a => a.Customer == selectedCustomer) ?? accounts.FirstOrDefault();
        if (accounts.Length == 0) amount.IsEnabled = pay.IsEnabled = false;
        Put(right, title, 0, 0);
        Put(right, invoices, 1, 0);
        Put(right, summary, 3, 0);
        Put(right, payments, 4, 0);
        Put(page, Surface(right), 0, 2);
        return page;
    }


    private void RegisterSale()
    {
        var dialog = new Window
        {
            Owner = this, Title = "매출전표 등록", Width = 1040, Height = 680, MinWidth = 820, MinHeight = 550,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Background = BackgroundBrush, FontFamily = FontFamily, FontSize = FontSize, Foreground = Navy
        };
        var page = new Grid { Margin = new Thickness(16) };
        Rows(page, 150, 12, -1, 12, 116);
        var fields = new Grid();
        Columns(fields, -1, -1, -1);
        Rows(fields, -1, -1);
        var date = new DatePicker { SelectedDate = Today };
        var customer = new ComboBox { IsEditable = true, ItemsSource = CustomerNames().ToArray() };
        var manager = new TextBox();
        var memo = new TextBox();
        Put(fields, Input("매출일", date), 0, 0);
        Put(fields, Input("거래처", customer), 0, 1);
        Put(fields, Input("담당자", manager), 0, 2);
        Put(fields, Input("비고", memo), 1, 0, 3);
        Put(page, Card("전표 기본 정보", fields), 0, 0);

        var lines = new ObservableCollection<DraftLine> { new() };
        var footer = new Grid();
        Rows(footer, -1, 40);
        var message = Label("", 13, false, Red);
        message.TextWrapping = TextWrapping.Wrap;
        message.Margin = new Thickness(0, 0, 12, 0);
        var amounts = new Grid { Background = Brushes.White };
        Columns(amounts, -1.35, -1, -1, -1, -1);
        var receipt = new PaymentInput("입금액 (원)", "전액 입금");
        Put(amounts, receipt, 0, 0);
        var supply = AmountBox(amounts, 1, "공급가액", Navy);
        var tax = AmountBox(amounts, 2, "부가세", Navy);
        var total = AmountBox(amounts, 3, "전표 합계", Blue);
        var debt = AmountBox(amounts, 4, "미수금", Red);
        Put(footer, amounts, 0, 0);

        void UpdateBalance() => debt.Text = receipt.Balance is long balance ? Won(balance) : "—";

        void UpdateAmounts()
        {
            var subtotal = lines.Sum(l => l.Supply);
            var vat = Vat(subtotal);
            var invoiceTotal = subtotal + vat;
            supply.Text = Won(subtotal);
            tax.Text = Won(vat);
            total.Text = Won(invoiceTotal);
            receipt.SetTotal(invoiceTotal);
            UpdateBalance();
        }

        receipt.Changed += UpdateBalance;
        var (editor, list) = CreateItemEditor(dialog, lines, "공급가액", UpdateAmounts);
        Put(page, editor, 2, 0);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
        var cancel = ActionButton("취소", Slate, () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        Sale? result = null;
        CashEntry? recordedReceipt = null;
        var save = ActionButton("저장", Blue, () =>
        {
            if (!list.CommitEdit(DataGridEditingUnit.Cell, true) || !list.CommitEdit(DataGridEditingUnit.Row, true)) return;
            if (date.SelectedDate is not DateTime saleDate || saleDate > Today || customer.Text.Trim().Length == 0)
            {
                message.Text = "오늘까지의 매출일과 거래처를 입력하세요.";
                return;
            }
            var entered = lines.Where(l => !l.Empty).ToArray();
            if (entered.Length == 0 || entered.Any(l => string.IsNullOrWhiteSpace(l.Product) || l.Supply == 0))
            {
                message.Text = "상품명, 수량(1~1,000,000), 양수 정수 단가를 입력하세요.";
                return;
            }
            var name = customer.Text.Trim();
            name = CustomerNames().FirstOrDefault(s => s.Equals(name, StringComparison.CurrentCultureIgnoreCase)) ?? name;
            var sale = new Sale(NextInvoiceNumber("S", sales.Select(sale => sale.Number)), saleDate, name, manager.Text.Trim(), memo.Text.Trim(),
                entered.Select(l => l.ToItem()).ToArray(), 0);
            receipt.SetTotal(sale.Total);
            if (receipt.Amount is not long paid)
            {
                message.Text = $"입금액은 0원 이상 {Won(sale.Total)} 이하의 정수로 입력하세요.";
                receipt.FocusAmount();
                return;
            }
            sale.Paid = paid;
            var registeredAt = DateTime.Now;
            if (SaveToDatabase(store => (result, recordedReceipt) = store.InsertSale(sale, registeredAt)) is { } issue)
            {
                message.Text = issue;
                return;
            }
            result ??= new Sale(sale.Number, sale.Date, sale.Customer, sale.Manager, sale.Memo, sale.Items, sale.Paid)
            {
                VoucherNumber = NextVoucherNumber(VoucherStem("S", registeredAt), sales.Select(row => row.DisplayNumber))
            };
            if (paid > 0)
                recordedReceipt ??= NumberLocalCash(new CashEntry(registeredAt.Date, name, result.Number, paid, true), registeredAt);
            dialog.DialogResult = true;
        });
        save.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(save);
        var commands = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        commands.Children.Add(buttons);
        commands.Children.Add(message);
        Put(footer, commands, 1, 0);
        Put(page, footer, 4, 0);
        dialog.Content = page;
        if (dialog.ShowDialog() == true && result is not null)
        {
            sales.Add(result);
            if (recordedReceipt is not null)
                cashEntries.Add(recordedReceipt);
            foreach (var item in result.Items)
                products.TryAdd(item.Product, item.Price);
            ShowPage("매출 관리", $"{result.DisplayNumber} 저장 완료", result.Number);
        }
    }

    private sealed class PaymentInput : StackPanel
    {
        private readonly TextBox amount = new() { Style = AmountInputStyle, MinHeight = 24, VerticalContentAlignment = VerticalAlignment.Center };
        private readonly CheckBox full;
        private long? total;
        private string manualAmount = "";

        public PaymentInput(string caption, string fullCaption)
        {
            Margin = new Thickness(10, 0, 12, 0);
            VerticalAlignment = VerticalAlignment.Center;
            var label = Label(caption, 12, color: Slate);
            AutomationProperties.SetLabeledBy(amount, label);
            full = new CheckBox
            {
                Content = fullCaption, Foreground = Navy, FontSize = 12,
                VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 0)
            };
            Children.Add(label);
            Children.Add(amount);
            Children.Add(full);

            amount.TextChanged += (_, _) => { if (full.IsChecked != true) Changed?.Invoke(); };
            full.Checked += (_, _) =>
            {
                manualAmount = amount.Text;
                amount.IsReadOnly = true;
                SetTotal(total);
                Changed?.Invoke();
            };
            full.Unchecked += (_, _) =>
            {
                amount.IsReadOnly = false;
                amount.Text = manualAmount;
                Changed?.Invoke();
            };
        }

        public event Action? Changed;

        public long? Amount
        {
            get
            {
                if (total is not long maximum) return null;
                if (full.IsChecked == true) return maximum;
                if (string.IsNullOrWhiteSpace(amount.Text)) return 0;
                return TryAmount(amount.Text, maximum, out var value, minimum: 0) ? value : null;
            }
        }

        public long? Balance => total - Amount;

        public void SetTotal(long? value)
        {
            total = value;
            if (full.IsChecked == true) amount.Text = value is long maximum ? FormatAmount(maximum) : "";
        }

        public void FocusAmount() => amount.Focus();
    }

    private (Border Panel, DataGrid Grid) CreateItemEditor(Window owner, ObservableCollection<DraftLine> lines, string amountTitle, Action updateAmounts)
    {
        var productColumn = Editable("상품명", nameof(DraftLine.Product), 3);
        var quantityColumn = Editable("수량", nameof(DraftLine.Quantity), 1);
        var priceColumn = Editable("단가 (원)", nameof(DraftLine.Price), 2);
        priceColumn.EditingElementStyle = AmountCellStyle;
        var list = Table(lines, productColumn, quantityColumn, priceColumn, Column(amountTitle, nameof(DraftLine.Supply), "N0"));
        list.IsReadOnly = false;

        string[] ProductNames() => products.Keys.Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var catalog = new ComboBox { Width = 160, ItemsSource = ProductNames() };
        AddField(toolbar, "등록 상품", catalog);
        void AddProduct(bool registerNew)
        {
            if (!list.CommitEdit(DataGridEditingUnit.Cell, true) || !list.CommitEdit(DataGridEditingUnit.Row, true)) return;
            var itemName = catalog.SelectedItem as string;
            if (registerNew)
            {
                itemName = EditProduct(owner, null);
                if (itemName is null) return;
                catalog.ItemsSource = ProductNames();
                catalog.SelectedItem = itemName;
            }
            var line = lines.FirstOrDefault(row => row.Empty);
            if (line is null)
            {
                line = new DraftLine();
                lines.Add(line);
            }
            var editColumn = productColumn;
            if (itemName is not null && products.TryGetValue(itemName, out var price))
            {
                line.Product = itemName;
                line.Quantity = "1";
                line.Price = FormatAmount(price);
                editColumn = quantityColumn;
            }
            list.SelectedItem = line;
            list.ScrollIntoView(line, editColumn);
            list.CurrentCell = new DataGridCellInfo(line, editColumn);
            list.Focus();
            list.BeginEdit();
        }
        toolbar.Children.Add(ActionButton("+ 상품 추가", Blue, () => AddProduct(registerNew: false)));
        var register = ActionButton("+ 신규 상품 등록", Green, () => AddProduct(registerNew: true));
        register.Margin = new Thickness(8, 0, 0, 0);
        toolbar.Children.Add(register);

        var remove = ActionButton("선택 삭제", Red, () =>
        {
            if (list.SelectedItem is not DraftLine row) return;
            list.CancelEdit(DataGridEditingUnit.Cell);
            list.CancelEdit(DataGridEditingUnit.Row);
            lines.Remove(row);
        });
        remove.Margin = new Thickness(8, 0, 0, 0);
        remove.IsEnabled = false;
        list.SelectionChanged += (_, _) => remove.IsEnabled = list.SelectedItem is DraftLine;
        toolbar.Children.Add(remove);

        void LineChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DraftLine.Supply)) updateAmounts();
        }
        foreach (var line in lines) line.PropertyChanged += LineChanged;
        lines.CollectionChanged += (_, e) =>
        {
            if (e.OldItems is not null) foreach (DraftLine row in e.OldItems) row.PropertyChanged -= LineChanged;
            if (e.NewItems is not null) foreach (DraftLine row in e.NewItems) row.PropertyChanged += LineChanged;
            updateAmounts();
        };
        updateAmounts();

        var editor = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        editor.Children.Add(toolbar);
        editor.Children.Add(list);
        return (Card("상품 목록", editor), list);
    }

    private static DataGrid SaleGrid(System.Collections.IEnumerable entries) => Table(entries,
        Column("일자", "Date", "yyyy-MM-dd"), Column("전표번호", nameof(Sale.DisplayNumber)), Column("거래처", "Customer", weight: 1.5),
        Column("담당자", "Manager"), Column("매출액", "Total", "N0"), Column("미수금", "Balance", "N0"));

    private static DataGrid ItemGrid(string amountTitle = "공급가액") => Table(null, Column("상품명", nameof(Item.Product), weight: 2),
        Column("수량", nameof(Item.Quantity), "N0"), Column("단가", nameof(Item.Price), "N0"), Column(amountTitle, nameof(Item.Supply), "N0"));

    private static DataGrid Table(System.Collections.IEnumerable? source, params DataGridColumn[] columns)
    {
        var grid = new DataGrid
        {
            ItemsSource = source, AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            CanUserDeleteRows = false, SelectionMode = DataGridSelectionMode.Single, HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, HorizontalGridLinesBrush = Line, RowHeight = 34,
            ColumnHeaderHeight = 34, Background = Brushes.White, BorderBrush = Line, AlternatingRowBackground = BackgroundBrush
        };
        foreach (var column in columns) grid.Columns.Add(column);
        return grid;
    }

    private static DataGridTextColumn Column(string title, string path, string? format = null, double weight = 1) => new()
    {
        Header = title, Binding = new Binding(path) { Mode = BindingMode.OneWay, StringFormat = format },
        Width = new DataGridLength(weight, DataGridLengthUnitType.Star), IsReadOnly = true
    };

    private static DataGridTextColumn Editable(string title, string path, double weight) => new()
    {
        Header = title, Binding = new Binding(path) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
        Width = new DataGridLength(weight, DataGridLengthUnitType.Star)
    };

    private static Style CreateAmountInputStyle(Style? basedOn = null)
    {
        var style = new Style(typeof(TextBox), basedOn);
        style.Setters.Add(new EventSetter(TextBox.TextChangedEvent, new TextChangedEventHandler(FormatAmountInput)));
        style.Setters.Add(new EventSetter(PreviewKeyDownEvent, new KeyEventHandler(SkipAmountSeparator)));
        return style;
    }

    private static string FormatAmount(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static void FormatAmountInput(object sender, TextChangedEventArgs e)
    {
        var input = (TextBox)sender;
        var text = input.Text;
        if (!TryParseAmount(text, out var value)) return;
        var formatted = FormatAmount(value);
        if (text == formatted) return;

        int MappedPosition(int index)
        {
            var digitsToRight = text.Skip(index).Count(char.IsAsciiDigit);
            var position = formatted.Length;
            while (position > 0 && digitsToRight > 0)
            {
                if (char.IsAsciiDigit(formatted[--position])) digitsToRight--;
            }
            return position;
        }

        var start = MappedPosition(input.SelectionStart);
        var end = MappedPosition(input.SelectionStart + input.SelectionLength);
        input.BeginChange();
        try
        {
            input.SelectAll();
            input.SelectedText = formatted;
            input.Select(start, end - start);
        }
        finally { input.EndChange(); }
    }

    private static void SkipAmountSeparator(object sender, KeyEventArgs e)
    {
        var input = (TextBox)sender;
        if (input.IsReadOnly || input.SelectionLength != 0 || Keyboard.Modifiers != ModifierKeys.None) return;
        var caret = input.CaretIndex;
        if (e.Key == Key.Back && caret > 0 && input.Text[caret - 1] == ',')
            input.CaretIndex = caret - 1;
        else if (e.Key == Key.Delete && caret < input.Text.Length && input.Text[caret] == ',')
            input.CaretIndex = caret + 1;
    }

    private static Border Card(string title, UIElement content)
    {
        var panel = new DockPanel();
        var label = Label(title, 15, true);
        label.Margin = new Thickness(0, 0, 0, 8);
        DockPanel.SetDock(label, Dock.Top);
        panel.Children.Add(label);
        panel.Children.Add(content);
        return Surface(panel);
    }

    private static Border Surface(UIElement content) => new()
    {
        Child = content, Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8), Padding = new Thickness(12)
    };

    private static TextBlock AmountBox(Grid parent, int column, string name, Brush color)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        panel.Children.Add(Label(name, 12, false, Slate));
        var value = Label(Won(0), 17, true, color);
        panel.Children.Add(value);
        Put(parent, panel, 0, column);
        return value;
    }

    private static void AddField(Panel parent, string title, FrameworkElement field)
    {
        var label = Label(title, 13, false, Slate);
        label.Margin = new Thickness(0, 0, 6, 0);
        parent.Children.Add(label);
        field.Margin = new Thickness(0, 0, 12, 0);
        field.VerticalAlignment = VerticalAlignment.Center;
        parent.Children.Add(field);
    }

    private static FrameworkElement Input(string name, Control field)
    {
        var panel = new DockPanel { Margin = new Thickness(0, 0, 12, 4) };
        var label = Label(name, 12, false, Slate);
        DockPanel.SetDock(label, Dock.Top);
        panel.Children.Add(label);
        field.VerticalContentAlignment = VerticalAlignment.Center;
        panel.Children.Add(field);
        return panel;
    }

    private static Button ActionButton(string title, Brush color, Action action)
    {
        var button = new Button
        {
            Content = title, Background = color, Foreground = Brushes.White,
            Padding = new Thickness(14, 0, 14, 0), MinHeight = 32, BorderThickness = new Thickness(0), Cursor = Cursors.Hand
        };
        var template = new ControlTemplate(typeof(Button));
        var box = new FrameworkElementFactory(typeof(Border));
        box.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        box.SetBinding(Border.BackgroundProperty, new Binding("Background") { RelativeSource = RelativeSource.TemplatedParent });
        box.SetBinding(Border.PaddingProperty, new Binding("Padding") { RelativeSource = RelativeSource.TemplatedParent });
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetBinding(HorizontalAlignmentProperty, new Binding("HorizontalContentAlignment") { RelativeSource = RelativeSource.TemplatedParent });
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        box.AppendChild(presenter);
        template.VisualTree = box;
        foreach (var (property, opacity) in new[] { (IsMouseOverProperty, .83), (Button.IsPressedProperty, .68), (IsEnabledProperty, .42) })
        {
            var trigger = new Trigger { Property = property, Value = property != IsEnabledProperty };
            trigger.Setters.Add(new Setter(OpacityProperty, opacity));
            template.Triggers.Add(trigger);
        }
        button.Template = template;
        button.Click += (_, _) => action();
        return button;
    }

    private static TextBlock Label(string text, double size = 14, bool bold = false, Brush? color = null) => new()
    {
        Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        Foreground = color ?? Navy, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static void Rows(Grid grid, params double[] sizes)
    {
        foreach (var size in sizes) grid.RowDefinitions.Add(new RowDefinition { Height = Length(size) });
    }

    private static void Columns(Grid grid, params double[] sizes)
    {
        foreach (var size in sizes) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = Length(size) });
    }

    private static GridLength Length(double size) => size < 0 ? new GridLength(-size, GridUnitType.Star) : new GridLength(size);
    private static void Put(Grid grid, UIElement child, int row, int column, int columnSpan = 1)
    {
        Grid.SetRow(child, row);
        Grid.SetColumn(child, column);
        Grid.SetColumnSpan(child, columnSpan);
        grid.Children.Add(child);
    }

    private static Brush Ink(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static bool SameMonth(DateTime first, DateTime second) => first.Year == second.Year && first.Month == second.Month;
    private static string Won(long value) => $"{value:N0}원";
    private static long Vat(long supply) => supply / 10;

    private IEnumerable<Account> OutstandingAccounts() => sales
        .Where(s => s.Balance > 0)
        .OrderByDescending(s => s.Date)
        .GroupBy(s => s.Customer)
        .Select(group => new Account(group.Key, group.Sum(s => s.Balance), group.Where(s => s.IsOverdue).Sum(s => s.Balance)));

    private static (List<Sale> Sales, List<Purchase> Purchases) SampleData(DateTime date)
    {
        var sales = new List<Sale>
        {
            new("S-1001", date, "대한상사", "김민수", "정기 납품",
                [new("복사용지 A4", 36, 25000), new("파일 홀더", 50, 6000)], 1_295_000),
            new("S-1002", date.AddDays(-1), "한국유통", "이서연", "", [new("택배 상자", 250, 8000)], 0),
            new("S-1003", date.AddDays(-4), "미래산업", "박지훈", "", [new("라벨 용지", 300, 12000)], 810_000),
            new("S-1004", date.AddDays(-45), "대한상사", "김민수", "", [new("파일 홀더", 500, 6000)], 325_000)
        };
        var purchases = new List<Purchase>
        {
            new(date, "동양산업", 850_000, 850_000),
            new(date.AddDays(-1), "미래산업", 1_500_000, 0),
            new(date.AddDays(-5), "미래산업", 900_000, 0),
            new(date.AddDays(-8), "동양산업", 700_000, 0),
            new(date.AddDays(-14), "새한문구", 1_950_000, 1_300_000),
            new(date.AddDays(-19), "새한문구", 500_000, 0)
        };

        long[] salesByMonth =
            [16_700_000, 17_800_000, 20_000_000, 15_800_000, 22_000_000, 18_600_000, 22_500_000, 21_000_000, 25_200_000, 22_933_333, 25_800_000, 26_700_000];
        long[] purchasesByMonth =
            [10_600_000, 11_400_000, 12_800_000, 10_000_000, 14_200_000, 11_900_000, 14_400_000, 13_400_000, 16_200_000, 15_684_411, 16_500_000, 17_000_000];
        var current = new DateTime(date.Year, date.Month, 1);
        var previous = current.AddMonths(-1);
        var first = new DateTime(date.Year, 1, 1);
        // Paid demo invoices fill out the history shown on the monthly chart.
        for (var month = previous < first ? previous : first; month <= current; month = month.AddMonths(1))
        {
            var salesTarget = month == current ? 25_800_000 : month == previous ? 22_933_333 : salesByMonth[month.Month - 1];
            var purchaseTarget = month == current ? 16_500_000 : month == previous ? 15_684_411 : purchasesByMonth[month.Month - 1];
            var remainingSales = salesTarget - sales.Where(s => SameMonth(s.Date, month)).Sum(s => s.Total);
            var remainingPurchases = purchaseTarget - purchases.Where(p => SameMonth(p.Date, month)).Sum(p => p.Total);
            var supply = remainingSales - (remainingSales + 1) / 11;
            sales.Add(new Sale($"S-{1001 + sales.Count}", month, "정우유통", "이서연", "월 정기 납품",
                [new("사무용품 세트", 1, (int)supply)], supply + Vat(supply)));
            purchases.Add(new Purchase(month, "새한문구", remainingPurchases, remainingPurchases));
        }
        for (var i = 0; i < purchases.Count; i++)
            purchases[i] = purchases[i] with { Number = $"P-{1001 + i}" };
        return (sales, purchases);
    }

    private sealed record Item(string Product, int Quantity, int Price)
    {
        public long Supply => (long)Quantity * Price;
    }

    private sealed record Purchase(DateTime Date, string Supplier, long Total, long Paid, string Number = "")
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? VoucherNumber { get; init; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string DisplayNumber => VoucherNumber ?? FormatInvoiceNumber(Number, "P", "P");
        [System.Text.Json.Serialization.JsonIgnore]
        public string PayableNumber => FormatInvoiceNumber(DisplayNumber, "P", "PY");
        public Item[] Items { get; init; } = [];
        public long Balance => Total - Paid;
    }
    private sealed record Account(string Customer, long Balance, long Overdue);

    private sealed class Sale(string number, DateTime date, string customer, string manager, string memo, Item[] items, long paid, long? storedTotal = null)
    {
        public string Number { get; } = number;
        public string? VoucherNumber { get; init; }
        public string DisplayNumber => VoucherNumber ?? FormatInvoiceNumber(Number, "S", "S");
        public string ReceivableNumber => FormatInvoiceNumber(DisplayNumber, "S", "RV");
        public DateTime Date { get; } = date;
        public DateTime Due => Date.AddDays(30);
        public string Customer { get; } = customer;
        public string Manager { get; } = manager;
        public string Memo { get; } = memo;
        public Item[] Items { get; } = items;
        private long Supply { get; } = items.Sum(i => i.Supply);
        public long Total => storedTotal ?? checked(Supply + Vat(Supply));
        public long Paid { get; set; } = paid;
        public long Balance => Total - Paid;
        public bool IsOverdue => Balance > 0 && Due < Today;
    }

    private sealed class DraftLine : INotifyPropertyChanged
    {
        private string product = "", quantity = "", price = "";
        public string Product { get => product; set { product = value; Changed(nameof(Product)); } }
        public string Quantity { get => quantity; set { quantity = value; Changed(nameof(Quantity)); } }
        public string Price { get => price; set { price = value; Changed(nameof(Price)); } }
        private int UnitPrice => TryAmount(Price, int.MaxValue, out var value) ? (int)value : 0;
        public long Supply => int.TryParse(Quantity, out var units) && units is > 0 and <= 1_000_000 ? (long)units * UnitPrice : 0;
        public bool Empty => string.IsNullOrWhiteSpace(Product) && string.IsNullOrWhiteSpace(Quantity) && string.IsNullOrWhiteSpace(Price);
        public Item ToItem() => new(Product.Trim(), int.Parse(Quantity), UnitPrice);
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed(string field)
        {
            PropertyChanged?.Invoke(this, new(field));
            PropertyChanged?.Invoke(this, new(nameof(Supply)));
        }
    }
}
