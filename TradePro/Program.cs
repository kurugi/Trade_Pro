using System.Windows;

namespace TradePro;

internal static class Program
{
    [STAThread]
    private static void Main() => new Application().Run(new MainWindow());
}
