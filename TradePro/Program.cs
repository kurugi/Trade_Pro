using System.Windows;
#if TRADEPRO_BUNDLE
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
#endif

namespace TradePro;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
#if TRADEPRO_BUNDLE
        var dataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TradePro", "LocalDatabase");
        BundledPostgres database;
        try
        {
            database = BundledPostgres.Start(AppContext.BaseDirectory, dataFolder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or
                                       CryptographicException or TimeoutException)
        {
            MessageBox.Show($"내장 PostgreSQL을 시작할 수 없습니다.\n\n{error.Message}\n\nDB 폴더: {dataFolder}",
                "TradePro", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        using (database)
            new Application().Run(new MainWindow(database));
#else
        new Application().Run(new MainWindow());
#endif
    }
}
