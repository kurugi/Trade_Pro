using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace TradePro;

internal sealed partial class MainWindow
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string BackupDirectory = Path.Combine(AppContext.BaseDirectory, "backup");
    private static readonly string PreferencesFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TradePro", "preferences.json");
    private int startPercent = 80;

    private void LoadPreferences()
    {
        try
        {
            if (File.Exists(PreferencesFile) &&
                JsonSerializer.Deserialize<Preferences>(File.ReadAllText(PreferencesFile)) is { StartPercent: >= 60 and <= 100 } saved)
                startPercent = saved.StartPercent;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            startPercent = 80;
        }
    }

    private void ApplyWindowSize()
    {
        var area = SystemParameters.WorkArea;
        var width = area.Width * startPercent / 100;
        var height = area.Height * startPercent / 100;
        MinWidth = Math.Min(1280, width);
        MinHeight = Math.Min(720, height);
        Width = width;
        Height = height;
        Left = area.Left + (area.Width - width) / 2;
        Top = area.Top + (area.Height - height) / 2;
    }

    private FrameworkElement SettingsPage()
    {
        var percent = new Slider
        {
            Minimum = 60, Maximum = 100, Value = startPercent, TickFrequency = 5, IsSnapToTickEnabled = true,
            Width = 230, VerticalAlignment = VerticalAlignment.Center
        };
        var value = Label($"{startPercent}%", 14, true);
        percent.ValueChanged += (_, _) => value.Text = $"{percent.Value:0}%";
        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        AddField(controls, "창 크기", percent);
        controls.Children.Add(value);
        var save = ActionButton("저장 및 적용", Blue, () =>
        {
            var selected = (int)percent.Value;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PreferencesFile)!);
                WriteJson(PreferencesFile, new Preferences(selected));
                startPercent = selected;
                WindowState = WindowState.Normal;
                ApplyWindowSize();
                status.Text = "창 크기 설정 저장 완료";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, "창 크기 설정을 저장할 수 없습니다.", "환경설정", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        });
        var page = new StackPanel();
        page.Children.Add(ActionPage("시작 창 크기", "작업 표시줄을 제외한 화면에서 창의 가로·세로 비율을 지정합니다.", controls, save));
        var connection = DatabaseSettings();
        connection.Margin = new Thickness(0, 12, 0, 12);
        page.Children.Add(connection);
        page.Children.Add(ActionPage("거래 데이터 초기화",
            "현재 전표·입출금·거래처·상품을 자동 백업한 뒤 모두 삭제합니다.",
            ActionButton("데이터 초기화", Red, ResetData)));
        return new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private Grid BackupPage() => ActionPage("거래 데이터 백업 및 복원",
        "전표·입출금·거래처·상품을 JSON으로 백업합니다. 복원하면 현재 데이터는 자동으로 백업되고 선택한 파일의 내용으로 교체됩니다.",
        ActionButton("백업 저장", Blue, SaveBackup), ActionButton("백업 복원", Green, RestoreBackup));

    private bool CanUseDataOperation(string title)
    {
        if (databaseBusy) return false;
        if (database is not null || databaseProfile is null) return true;
        MessageBox.Show(this, "환경설정에서 PostgreSQL에 먼저 연결하세요.", title,
            MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    private async void SaveBackup()
    {
        if (!CanUseDataOperation("백업 저장")) return;
        var dialog = new SaveFileDialog
        {
            Title = "TradePro 백업 저장", Filter = "TradePro JSON 백업 (*.json)|*.json", DefaultExt = ".json",
            InitialDirectory = GetBackupDialogDirectory(),
            FileName = $"TradePro-{DateTime.Now:yyyyMMdd-HHmmss}.json", OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;
        var store = database;
        databaseBusy = true;
        try
        {
            var local = store is null ? CaptureBackup() : null;
            status.Text = "백업 저장 중";
            await Task.Run(() => WriteJson(dialog.FileName, local ?? store!.Read()));
            if (!databaseClosed) status.Text = "백업 저장 완료";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException || IsDatabaseError(error))
        {
            if (databaseClosed) return;
            var message = IsDatabaseError(error) ? DescribeDatabaseError(error) : "백업 파일을 저장할 수 없습니다.";
            status.Text = message;
            MessageBox.Show(this, message, "백업 및 복원", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { databaseBusy = false; }
    }

    private async void RestoreBackup()
    {
        if (!CanUseDataOperation("백업 복원")) return;
        var dialog = new OpenFileDialog
        {
            Title = "TradePro 백업 선택", Filter = "TradePro JSON 백업 (*.json)|*.json", CheckFileExists = true,
            InitialDirectory = GetBackupDialogDirectory()
        };
        if (dialog.ShowDialog(this) != true) return;
        var store = database;
        var target = databaseProfile is null ? "예시 모드" : $"{databaseProfile.Host}:{databaseProfile.Port}/{databaseProfile.Database}";
        var recoveryPath = RecoveryPath("복원전");
        var restoring = false;
        databaseBusy = true;
        try
        {
            var snapshot = await Task.Run(() => ReadBackup(dialog.FileName));
            if (databaseClosed) return;
            var prompt = $"복원 대상  {target}\n백업 파일  {Path.GetFileName(dialog.FileName)}\n" +
                $"매출 {snapshot.Sales.Length:N0}건 · 매입 {snapshot.Purchases.Length:N0}건 · 입출금 {snapshot.Cash.Length:N0}건\n\n" +
                "기존 데이터를 자동 백업한 후 선택한 파일의 내용으로 교체할까요?";
            if (MessageBox.Show(this, prompt, "백업 복원",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

            restoring = true;
            status.Text = "백업 복원 중";
            var restored = await ReplaceData(snapshot, store, recoveryPath);
            if (databaseClosed) return;
            ApplyBackup(restored);
            reloadRequired = false;
            databaseBusy = false;
            ShowPage("대시보드", "백업 복원 완료");
            MessageBox.Show(this, $"복원했습니다. 복원 전 데이터는 다음 파일에 보관했습니다.\n\n{recoveryPath}",
                "백업 복원", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException || IsDatabaseError(error))
        {
            if (databaseClosed) return;
            var message = "TradePro 백업을 읽을 수 없거나 파일 내용이 올바르지 않습니다.";
            if (restoring)
            {
                message = DescribeReplacementError(store, error);
                status.Text = message;
            }
            MessageBox.Show(this, message, "백업 및 복원",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { databaseBusy = false; }
    }

    private async void ResetData()
    {
        const string title = "데이터 초기화";
        if (!CanUseDataOperation(title)) return;

        var password = new PasswordBox();
        if (!EditRecord(this, title, "확인", () =>
            {
                if (password.Password == "1024") return null;
                password.Clear();
                password.Focus();
                return "초기화 비밀번호가 올바르지 않습니다.";
            }, ("초기화 비밀번호", password))) return;
        password.Clear();

        var store = database;
        var target = databaseProfile is null
            ? "현재 실행 중인 예시 데이터"
            : $"{databaseProfile.Host}:{databaseProfile.Port}/{databaseProfile.Database}";
        var prompt = $"초기화 대상  {target}\n\n전표·입출금·거래처·상품을 백업한 뒤 모두 삭제할까요?";
        if (MessageBox.Show(this, prompt, title, MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        var recoveryPath = RecoveryPath("초기화전");
        databaseBusy = true;
        status.Text = "데이터 초기화 중";
        try
        {
            var cleared = await ReplaceData(new Backup(1, [], [], [], [], []), store, recoveryPath);
            if (databaseClosed) return;
            ApplyBackup(cleared);
            reloadRequired = false;
            databaseBusy = false;
            ShowPage("대시보드", "데이터 초기화 완료");
            MessageBox.Show(this, $"데이터를 초기화했습니다. 초기화 전 데이터는 다음 파일에 보관했습니다.\n\n{recoveryPath}",
                title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException || IsDatabaseError(error))
        {
            if (databaseClosed) return;
            status.Text = DescribeReplacementError(store, error);
            MessageBox.Show(this, status.Text, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { databaseBusy = false; }
    }

    private static string GetBackupDialogDirectory()
    {
        try
        {
            return Directory.CreateDirectory(BackupDirectory).FullName;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The file dialog can still browse another location.
            return string.Empty;
        }
    }

    private static string RecoveryPath(string action) => Path.Combine(BackupDirectory,
        $"TradePro-{action}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");

    private Task<Backup> ReplaceData(Backup snapshot, PostgresStore? store, string recoveryPath)
    {
        var current = store is null ? CaptureBackup() : null;
        return Task.Run(() =>
        {
            void SaveCurrent(Backup original)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(recoveryPath)!);
                WriteJson(recoveryPath, original);
            }
            if (store is not null) return store.Restore(snapshot, SaveCurrent);
            SaveCurrent(current!);
            return snapshot;
        });
    }

    private string DescribeReplacementError(PostgresStore? store, Exception error)
    {
        var message = IsDatabaseError(error) ? DescribeDatabaseError(error) : "작업 전 자동 백업을 저장할 수 없습니다.";
        if (store is not null && error is Npgsql.NpgsqlException and not Npgsql.PostgresException or TimeoutException)
        {
            reloadRequired = true;
            message += " 환경설정에서 DB 데이터를 새로고침하세요.";
        }
        return message;
    }

    private Backup CaptureBackup() => new(1, sales.Select(sale => new SaleBackup(sale.Number, sale.Date, sale.Customer,
            sale.Manager, sale.Memo, sale.Items, sale.Paid, sale.Total) { VoucherNumber = sale.VoucherNumber }).ToArray(), purchases.ToArray(), cashEntries.ToArray(),
        partners.Values.ToArray(), products.Select(pair => new ProductRow(pair.Key, pair.Value)).ToArray());

    private void ApplyBackup(Backup snapshot)
    {
        var restoredSales = snapshot.Sales.Select(row => new Sale(row.Number, row.Date, row.Customer, row.Manager,
            row.Memo, row.Items, row.Paid, row.Total) { VoucherNumber = row.VoucherNumber }).ToArray();
        sales.Clear();
        sales.AddRange(restoredSales);
        purchases.Clear();
        purchases.AddRange(snapshot.Purchases);
        cashEntries.Clear();
        cashEntries.AddRange(snapshot.Cash);
        partners.Clear();
        foreach (var partner in snapshot.Partners) partners.Add(partner.Name, partner);
        products.Clear();
        foreach (var product in snapshot.Products) products.Add(product.Name, product.Price);
    }

    private static Backup ReadBackup(string path)
    {
        var backup = JsonSerializer.Deserialize<Backup>(File.ReadAllText(path));
        if (backup is not { Version: 1, Sales: not null, Purchases: not null, Cash: not null, Partners: not null, Products: not null })
            throw new InvalidDataException();

        var invoices = new Dictionary<(bool Receipt, string Number), (string Customer, long Paid)>();
        var voucherNumbers = new HashSet<string>(StringComparer.Ordinal);
        long salesTotal = 0;
        long purchaseTotal = 0;
        foreach (var row in backup.Sales)
        {
            if (row is null || string.IsNullOrWhiteSpace(row.Number) || string.IsNullOrWhiteSpace(row.Customer) ||
                row.Date == default || row.Date > DateTime.MaxValue.AddDays(-30) || row.Manager is null || row.Memo is null ||
                row.Items is null || (row.Items.Length == 0 && row.Total is null) ||
                !ValidVoucherNumber(row.VoucherNumber, 'S', voucherNumbers) ||
                row.Items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Product) || item.Quantity <= 0 || item.Price < 0))
                throw new InvalidDataException();
            var supply = row.Items.Sum(item => item.Supply);
            var total = row.Total ?? checked(supply + Vat(supply));
            salesTotal = checked(salesTotal + total);
            if (total < 0 || row.Paid < 0 || row.Paid > total || !invoices.TryAdd((true, row.Number), (row.Customer, row.Paid)))
                throw new InvalidDataException();
        }
        foreach (var row in backup.Purchases)
        {
            if (row is null || string.IsNullOrWhiteSpace(row.Number) || string.IsNullOrWhiteSpace(row.Supplier) ||
                row.Date == default || row.Total < 0 || row.Paid < 0 || row.Paid > row.Total ||
                row.Items is null || row.Items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Product) || item.Quantity <= 0 || item.Price <= 0) ||
                !ValidVoucherNumber(row.VoucherNumber, 'P', voucherNumbers) ||
                (row.Items.Length > 0 && row.Items.Sum(item => item.Supply) != row.Total) ||
                !invoices.TryAdd((false, row.Number), (row.Supplier, row.Paid)))
                throw new InvalidDataException();
            purchaseTotal = checked(purchaseTotal + row.Total);
        }
        var cash = new Dictionary<(bool Receipt, string Number), long>();
        foreach (var row in backup.Cash)
        {
            if (row is null || string.IsNullOrWhiteSpace(row.Number) || row.Amount <= 0 ||
                (row.VoucherNumber is not null && row.Date is null) ||
                !ValidVoucherNumber(row.VoucherNumber, row.IsReceipt ? 'I' : 'O', voucherNumbers) ||
                !invoices.TryGetValue((row.IsReceipt, row.Number), out var invoice) || row.Customer != invoice.Customer)
                throw new InvalidDataException();
            var key = (row.IsReceipt, row.Number);
            cash[key] = checked(cash.GetValueOrDefault(key) + row.Amount);
        }
        if (invoices.Any(pair => pair.Value.Paid != cash.GetValueOrDefault(pair.Key)))
            throw new InvalidDataException();
        if (backup.Partners.Any(partner => partner is null || string.IsNullOrWhiteSpace(partner.Name) || partner.Contact is null || partner.Memo is null) ||
            backup.Products.Any(product => product is null || string.IsNullOrWhiteSpace(product.Name) || product.Price < 0) ||
            backup.Partners.Select(partner => partner.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).Count() != backup.Partners.Length ||
            backup.Products.Select(product => product.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).Count() != backup.Products.Length)
            throw new InvalidDataException();
        return backup;
    }

    private static bool ValidVoucherNumber(string? number, char prefix, HashSet<string> existing)
    {
        if (number is null) return true;
        if (number.Length < 12 || number[0] != prefix || number[1] != '-' ||
            !DateTime.TryParseExact(number.AsSpan(2, 10), "yyMMddHHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return false;
        if (number.Length > 12 && (number[12] != '-' ||
            !int.TryParse(number.AsSpan(13), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) ||
            sequence < 2 || !number.AsSpan(13).SequenceEqual(sequence.ToString("D2", CultureInfo.InvariantCulture))))
            return false;
        return existing.Add(number);
    }

    private static void WriteJson<T>(string path, T value)
    {
        var directory = Path.GetDirectoryName(path)!;
        var temporary = Path.Combine(directory, $".tradepro-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static Grid ActionPage(string title, string description, params FrameworkElement[] content)
    {
        var panel = new StackPanel { Margin = new Thickness(4) };
        var note = Label(description, 14, color: Slate);
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(0, 0, 0, 16);
        panel.Children.Add(note);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var element in content)
        {
            element.Margin = new Thickness(0, 0, 10, 0);
            row.Children.Add(element);
        }
        panel.Children.Add(row);
        var page = new Grid();
        var card = Card(title, panel);
        card.VerticalAlignment = VerticalAlignment.Top;
        Put(page, card, 0, 0);
        return page;
    }

    private sealed record Preferences(int StartPercent);
    private sealed record SaleBackup(string Number, DateTime Date, string Customer, string Manager, string Memo, Item[] Items, long Paid, long? Total = null)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? VoucherNumber { get; init; }
    }
    private sealed record Backup(int Version, SaleBackup[] Sales, Purchase[] Purchases, CashEntry[] Cash, Partner[] Partners, ProductRow[] Products);
}
