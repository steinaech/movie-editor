using System.Windows;

namespace MovieEditor.App;

public partial class App : Application
{
    private void Application_Startup(object sender, StartupEventArgs e)
    {
        bool smokeTest = false;
        string? clip1 = null;
        string? clip2 = null;

        for (int i = 0; i < e.Args.Length; i++)
        {
            if (string.Equals(e.Args[i], "--smoke-test", StringComparison.OrdinalIgnoreCase))
            {
                smokeTest = true;
            }
            else if (clip1 is null)
            {
                clip1 = e.Args[i];
            }
            else if (clip2 is null)
            {
                clip2 = e.Args[i];
            }
        }

        var window = new MainWindow(clip1, clip2, smokeTest);
        MainWindow = window;
        window.Show();
    }
}
