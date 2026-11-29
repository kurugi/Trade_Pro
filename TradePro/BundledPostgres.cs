using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TradePro;

internal sealed class BundledPostgres : IDisposable
{
    internal const string DatabaseName = "trade_db";
    internal const string Username = "tradepro";
    private const string Loopback = "127.0.0.1";
    private const string KeyFile = "tradepro.key";

    private readonly string bundleDirectory;
    private readonly string dataRoot;
    private readonly string postgresBin;
    private readonly string logFile;
    private readonly FileStream instanceLock;

    internal string DataDirectory { get; }
    internal int Port { get; private set; }
    internal string Password { get; private set; } = "";

    private BundledPostgres(string bundleDirectory, string dataRoot)
    {
        this.bundleDirectory = Path.Combine(bundleDirectory, "database");
        this.dataRoot = dataRoot;
        postgresBin = Path.Combine(this.bundleDirectory, "postgresql", "bin");
        logFile = Path.Combine(dataRoot, "postgresql.log");
        DataDirectory = Path.Combine(dataRoot, "data");

        if (!File.Exists(Path.Combine(postgresBin, "pg_ctl.exe")))
            throw new FileNotFoundException("PostgreSQL 실행 파일이 없습니다. 배포 ZIP 전체를 압축 해제하세요.");

        Directory.CreateDirectory(dataRoot);
        try
        {
            instanceLock = File.Open(Path.Combine(dataRoot, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xffff) == 32)
        {
            throw new IOException("TradePro가 이미 실행 중입니다. 열려 있는 창을 사용하세요.", error);
        }
    }

    internal static BundledPostgres Start(string bundleDirectory, string dataRoot)
    {
        var database = new BundledPostgres(bundleDirectory, dataRoot);
        try
        {
            if (!Directory.Exists(database.DataDirectory))
                database.Initialize();

            database.Password = Convert.ToHexString(ProtectedData.Unprotect(
                File.ReadAllBytes(Path.Combine(database.DataDirectory, KeyFile)), null, DataProtectionScope.CurrentUser));
            database.Port = database.StartServer(database.DataDirectory);
            return database;
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    private void Initialize()
    {
        var backup = Path.Combine(bundleDirectory, DatabaseName + ".backup");
        if (!File.Exists(backup))
            throw new FileNotFoundException("초기 DB 백업 파일이 없습니다. 배포 ZIP 전체를 압축 해제하세요.");

        // Only publish the initialized cluster after the complete snapshot has been restored.
        var staging = Path.Combine(dataRoot, "initializing");
        if (Directory.Exists(staging))
        {
            if ((File.GetAttributes(staging) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("DB 초기화 폴더가 다른 위치로 연결되어 있습니다.");
            StopServer(staging);
            Directory.Delete(staging, recursive: true);
        }

        var key = RandomNumberGenerator.GetBytes(32);
        var password = Convert.ToHexString(key);
        var passwordFile = Path.Combine(dataRoot, "init-password.tmp");
        try
        {
            File.WriteAllText(passwordFile, password + "\n", Encoding.ASCII);
            // initdb inserts the Windows install path into SQL. The restored database uses the backup's UTF-8 encoding.
            Run("initdb", null, ["-D", staging, "--encoding=SQL_ASCII", "--no-locale", "--username=" + Username,
                "--auth=scram-sha-256", "--pwfile=" + passwordFile, "--no-instructions"]);
        }
        finally
        {
            File.Delete(passwordFile);
        }

        try
        {
            var port = StartServer(staging);
            Run("pg_restore", password, ["--host", Loopback, "--port", port.ToString(), "--username", Username,
                "--dbname", "postgres", "--create", "--exit-on-error", "--no-owner", "--no-privileges", "--no-password", backup]);
        }
        finally
        {
            StopServer(staging);
        }

        File.WriteAllBytes(Path.Combine(staging, KeyFile), ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
        Directory.Move(staging, DataDirectory);
    }

    private int StartServer(string cluster)
    {
        StopServer(cluster);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        Run("pg_ctl", null, ["start", "-D", cluster, "-l", logFile, "-w", "-t", "20",
            "-o", $"-h {Loopback} -p {port} -c max_connections=20 -c shared_buffers=32MB"]);
        return port;
    }

    private void StopServer(string cluster)
    {
        if (File.Exists(Path.Combine(cluster, "postmaster.pid")) &&
            Run("pg_ctl", null, ["status", "-D", cluster], allowedExitCode: 3) == 0)
            Run("pg_ctl", null, ["stop", "-D", cluster, "-w", "-t", "20", "-m", "fast"]);
    }

    private int Run(string command, string? password, string[] arguments, int allowedExitCode = 0)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(postgresBin, command + ".exe"))
        {
            WorkingDirectory = postgresBin,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        foreach (var key in startInfo.Environment.Keys.Where(key => key.StartsWith("PG", StringComparison.OrdinalIgnoreCase)).ToArray())
            startInfo.Environment.Remove(key);
        if (password is not null) startInfo.Environment["PGPASSWORD"] = password;

        using var process = Process.Start(startInfo) ?? throw new IOException($"{command}를 실행할 수 없습니다.");
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(120_000))
        {
            if (!process.HasExited) process.Kill();
            throw new TimeoutException($"{command} 작업 시간이 초과됐습니다. 로그: {logFile}");
        }

        var code = process.ExitCode;
        if (code != 0 && code != allowedExitCode)
        {
            var message = errors.Wait(TimeSpan.FromSeconds(1)) ? errors.Result.Trim() : "";
            throw new IOException($"{command} 실행 실패 ({code}). {message}\n로그: {logFile}");
        }
        return code;
    }

    public void Dispose()
    {
        try { StopServer(DataDirectory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or TimeoutException)
        {
            Trace.TraceError(error.Message);
        }
        finally { instanceLock.Dispose(); }
    }
}
