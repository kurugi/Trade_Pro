using System.IO;
using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Npgsql;

namespace TradePro;

internal sealed partial class MainWindow
{
#if TRADEPRO_BUNDLE
    private readonly BundledPostgres bundledDatabase;
#endif
    private static readonly string DatabaseProfileFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TradePro", "database.json");
    private DatabaseProfile? databaseProfile;
    private PostgresStore? database;
    private bool databaseBusy;
    private bool reloadRequired;
    private bool databaseClosed;

    private string databaseStatus => databaseBusy ? "PostgreSQL 연결 확인 중" :
        database is not null && !reloadRequired ? $"PostgreSQL 연결됨 · {databaseProfile!.Database}" :
        databaseProfile is not null ? "PostgreSQL 연결 또는 새로고침 필요" : "예시 데이터";

    private async void OpenSavedDatabase(object sender, RoutedEventArgs e)
    {
        Loaded -= OpenSavedDatabase;
#if TRADEPRO_BUNDLE
        var errorMessage = await ConnectDatabase(databaseProfile!, bundledDatabase.Password);
#else
        try
        {
            if (File.Exists(DatabaseProfileFile))
                databaseProfile = JsonSerializer.Deserialize<DatabaseProfile>(File.ReadAllText(DatabaseProfileFile));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            status.Text = "PostgreSQL 설정을 읽을 수 없습니다. 환경설정에서 연결하세요.";
            return;
        }
        if (databaseProfile is null) return;
        if (!databaseProfile.IsValid)
        {
            status.Text = "PostgreSQL 연결 설정을 확인하세요.";
            return;
        }

        ApplyBackup(new Backup(1, [], [], [], [], []));
        ShowPage("대시보드");
        var errorMessage = await ConnectDatabase(databaseProfile, "1024", remember: false);
#endif
        if (errorMessage is not null) status.Text = errorMessage;
    }

    private FrameworkElement DatabaseSettings()
    {
        var panel = new StackPanel();
        var details = Label(databaseStatus, 13, color: Slate);
        details.TextWrapping = TextWrapping.Wrap;
        details.TextTrimming = TextTrimming.None;
        details.Margin = new Thickness(0, 10, 0, 0);
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
#if TRADEPRO_BUNDLE
        var explanation = Label($"이 Windows 계정의 내장 PostgreSQL에 거래 데이터를 저장합니다.\n{bundledDatabase.DataDirectory}", 13, color: Slate);
        explanation.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(explanation);
        var connect = ActionButton("DB 다시 연결", Blue, async () =>
        {
            if (databaseBusy) return;
            var error = await ConnectDatabase(databaseProfile!, bundledDatabase.Password);
            if (error is not null) details.Text = error;
        });
#else
        var profile = databaseProfile is { IsValid: true } saved ? saved : new DatabaseProfile("localhost", 5432, "trade_db", "postgres");
        var host = new TextBox { Text = profile.Host };
        var port = new TextBox { Text = profile.Port.ToString() };
        var name = new TextBox { Text = profile.Database };
        var user = new TextBox { Text = profile.Username };
        var password = new PasswordBox();
        var explanation = Label("기존 tradepro 전표 테이블과 입출금·거래처·상품 보조 테이블을 사용합니다. 비밀번호는 현재 세션에서만 사용합니다.", 13, color: Slate);
        explanation.TextWrapping = TextWrapping.Wrap;
        explanation.Margin = new Thickness(0, 0, 0, 12);
        panel.Children.Add(explanation);

        var fields = new Grid();
        Columns(fields, -2, -1, -2, -2, -2);
        foreach (var (caption, field, column) in new (string, Control, int)[]
        {
            ("서버", host, 0), ("포트", port, 1), ("데이터베이스", name, 2), ("사용자", user, 3), ("비밀번호", password, 4)
        })
        {
            field.MinHeight = 32;
            Put(fields, Input(caption, field), 0, column);
        }
        panel.Children.Add(fields);

        var connect = ActionButton("PostgreSQL 연결", Blue, async () =>
        {
            if (databaseBusy) return;
            if (!int.TryParse(port.Text, out var portNumber))
            {
                details.Text = "포트를 숫자로 입력하세요.";
                return;
            }
            var target = new DatabaseProfile(host.Text.Trim(), portNumber, name.Text.Trim(), user.Text.Trim());
            if (!target.IsValid)
            {
                details.Text = "서버 주소, 포트, 데이터베이스명, 사용자를 확인하세요.";
                return;
            }
            details.Text = "PostgreSQL에 접속하는 중입니다.";
            var secret = password.Password;
            password.Clear();
            var error = await ConnectDatabase(target, secret, remember: true);
            if (error is not null) details.Text = error;
        });
#endif
        var reload = ActionButton("DB 데이터 새로고침", Green, async () =>
        {
            var store = database;
            if (store is null || databaseBusy) return;
            databaseBusy = true;
            details.Text = "데이터를 불러오는 중입니다.";
            try
            {
                var snapshot = await Task.Run(store.Read);
                if (databaseClosed) return;
                ApplyBackup(snapshot);
                reloadRequired = false;
                databaseBusy = false;
                ShowPage("대시보드", "PostgreSQL 데이터를 불러왔습니다.");
            }
            catch (Exception error) when (IsDatabaseError(error))
            {
                details.Text = DescribeDatabaseError(error);
                status.Text = details.Text;
            }
            finally { databaseBusy = false; }
        });
        reload.IsEnabled = database is not null;
        reload.Margin = new Thickness(8, 0, 0, 0);
        commands.Children.Add(connect);
        commands.Children.Add(reload);
        panel.Children.Add(commands);
        panel.Children.Add(details);
        var card = Card("PostgreSQL 연결 설정", panel);
        card.VerticalAlignment = VerticalAlignment.Top;
        return card;
    }

    private async Task<string?> ConnectDatabase(DatabaseProfile profile, string password, bool remember = false)
    {
        databaseBusy = true;
        status.Text = databaseStatus;
        try
        {
            var (store, snapshot) = await Task.Run(() => PostgresStore.Open(profile, password));
            if (databaseClosed)
            {
                store.Dispose();
                return null;
            }
            ApplyBackup(snapshot);
            database?.Dispose();
            database = store;
            databaseProfile = profile;
            reloadRequired = false;
            var notice = "PostgreSQL 데이터를 불러왔습니다.";
            if (remember)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(DatabaseProfileFile)!);
                    WriteJson(DatabaseProfileFile, profile);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    notice = "이번 실행에서 연결했습니다. 연결 설정 파일을 저장할 수 없습니다.";
                }
            }
            databaseBusy = false;
            ShowPage("대시보드", notice);
            return null;
        }
        catch (Exception error) when (IsDatabaseError(error))
        {
            var message = DescribeDatabaseError(error);
            status.Text = message;
            return message;
        }
        finally { databaseBusy = false; }
    }

    private string? SaveToDatabase(Action<PostgresStore> save)
    {
        if (databaseBusy) return "PostgreSQL 연결 확인 중입니다. 잠시 후 다시 시도하세요.";
        if (database is null) return databaseProfile is null ? null : "환경설정에서 PostgreSQL에 연결한 후 저장하세요.";
        if (reloadRequired) return "환경설정에서 DB 데이터를 새로고침한 후 다시 시도하세요.";
        try
        {
            save(database);
            return null;
        }
        catch (Exception error) when (IsDatabaseError(error))
        {
            reloadRequired = error is not PostgresException or PostgresException { SqlState: "23505" or "40001" };
            var message = DescribeDatabaseError(error);
            return reloadRequired ? message + " 환경설정에서 DB 데이터를 새로고침하세요." : message;
        }
    }

    private static bool IsDatabaseError(Exception error) =>
        error is NpgsqlException or TimeoutException or InvalidDataException or OverflowException;

    private static string DescribeDatabaseError(Exception error) => error switch
    {
        InvalidDataException invalid => invalid.Message,
        PostgresException { SqlState: "28P01" or "28000" } => "PostgreSQL 사용자명과 비밀번호를 확인하세요.",
        PostgresException { SqlState: "3D000" } => "PostgreSQL 데이터베이스명을 확인하세요.",
        PostgresException { SqlState: "42501" } => "tradepro 스키마와 테이블에 대한 PostgreSQL 권한을 확인하세요.",
        PostgresException { SqlState: "42P01" or "42703" or "42883" } => "PostgreSQL의 tradepro 테이블, 뷰, 함수 구조가 제공된 DDL과 일치하는지 확인하세요.",
        PostgresException { SqlState: "P0001" } => "PostgreSQL에서 입금을 거부했습니다. 미수금과 입금액을 확인하세요.",
        PostgresException { SqlState: "23505" } => "다른 연결에서 같은 번호를 사용했습니다.",
        PostgresException server => $"PostgreSQL 작업을 완료하지 못했습니다. 오류 코드 {server.SqlState}",
        OverflowException => "데이터베이스에 지원 범위를 벗어난 금액이 있습니다.",
        _ => "PostgreSQL 서버 연결 또는 저장 결과를 확인할 수 없습니다. 주소, 포트, 계정 설정을 확인하세요."
    };

    private sealed record DatabaseProfile(string Host, int Port, string Database, string Username)
    {
        public bool IsValid => !string.IsNullOrWhiteSpace(Host) && !Host.Contains(',') && Port is >= 1 and <= 65535 &&
            !string.IsNullOrWhiteSpace(Database) && !string.IsNullOrWhiteSpace(Username);

        public NpgsqlConnectionStringBuilder Connection(string password)
        {
            var connection = new NpgsqlConnectionStringBuilder
            {
                Host = Host, Port = Port, Database = Database, Username = Username, ApplicationName = "TradePro",
                Timeout = 5, CommandTimeout = 10,
                SslMode = Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                    (IPAddress.TryParse(Host, out var address) && IPAddress.IsLoopback(address)) ? SslMode.Prefer : SslMode.VerifyFull
            };
            if (!string.IsNullOrEmpty(password)) connection.Password = password;
            return connection;
        }
    }
}
