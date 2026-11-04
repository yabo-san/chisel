using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core;
using Avalonia.Data.Core.Plugins;
using Avalonia.Markup.Xaml;
using Rockwall2.Editor.Common;
using Rockwall2.Editor.Common.Utils;
using Rockwall2.ViewModels;
using Rockwall2.Views;
using System.Linq;
using System.Threading.Tasks;

namespace Rockwall2;
public partial class App : Application
{
    public static EditorHost Host { get; private set; } = null!;
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override async void OnFrameworkInitializationCompleted()
    {
        Host = new EditorHost();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            DisableAvaloniaDataAnnotationValidation();

            EditorAutotest.ParseArgs(desktop.Args ?? []);

            bool success;
            if (EditorAutotest.Active)
            {
                // Scripted run: the config comes from the command line, no start window.
                success = EditorAutotest.LoadConfig();
            }
            else
            {
                var setup = new StartWindow();
                desktop.MainWindow = setup;
                setup.Show();

                var tcs = new TaskCompletionSource<bool>();
                setup.Closed += (_, _) => tcs.TrySetResult(setup.Result == true);
                success = await tcs.Task;
            }

            if (!success)
            {
                desktop.Shutdown();
                return;
            }

            var main = new MainWindow();
            desktop.MainWindow = main;
            if (EditorAutotest.Active) EditorAutotest.PrepareWindow(main);
            main.Show();
            main.InitMainWindow();
            if (EditorAutotest.Active)
            {
                // InitializeComponent (above) applied the XAML's Maximized state; place it again now.
                EditorAutotest.PlaceWindow(main);
                EditorAutotest.Begin(main);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void DisableAvaloniaDataAnnotationValidation()
    {
        // Get an array of plugins to remove
        var dataValidationPluginsToRemove =
            BindingPlugins.DataValidators.OfType<DataAnnotationsValidationPlugin>().ToArray();

        // remove each entry found
        foreach (var plugin in dataValidationPluginsToRemove)
        {
            BindingPlugins.DataValidators.Remove(plugin);
        }
    }
}