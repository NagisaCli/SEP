using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.DependencyInjection;
using SEP.App;
using SEP.App.Services;
using SEP.App.Views.Dialogs;
using SEP.App.Views.Pages;
using SEP.App.ViewModels;

internal static class DialogRendering
{
    public static void Run(IProjectCatalog catalog, ModuleCatalog modules, LaunchProfileStore profiles,
        ProjectEnvironmentService environments, string output)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
                using var sessions = new SessionService(catalog);
                var launcher = new ModuleLaunchService(catalog, environments, profiles, new SepDataStore(output), sessions);
                var provider = new ServiceCollection().AddSingleton(modules).AddSingleton(profiles).AddSingleton(environments)
                    .AddSingleton<IProjectCatalog>(catalog).AddSingleton(launcher).AddSingleton<ToastService>().AddSingleton<ModulesViewModel>().BuildServiceProvider();
                typeof(App).GetProperty(nameof(App.Services), BindingFlags.Public | BindingFlags.Static)!.SetValue(null, provider);
                var launch = new ModuleLaunchDialog(catalog, catalog.Projects.First());
                if (((ComboBox)launch.FindName("ModuleBox")).Items.Count != 18) throw new InvalidOperationException("Module picker is incomplete.");
                Render(launch, Path.Combine(output, "launch-dialog.png"));
                var group = new ModuleLaunchDialog(catalog, catalog.Projects.First(), catalog.Projects);
                if (((ComboBox)group.FindName("ProjectBox")).Items.Count != catalog.Projects.Count) throw new InvalidOperationException("Project-set primary picker is incomplete.");
                Render(group, Path.Combine(output, "project-set-dialog.png"));
                var paths = new ModulePathsDialog(catalog, modules);
                Render(paths, Path.Combine(output, "module-paths.png"));
                var page = new ModulesPage();
                var vm = (ModulesViewModel)page.DataContext;
                var modulePicker = (System.Windows.Controls.Primitives.Selector)page.FindName("ModuleBox");
                var projectPicker = (System.Windows.Controls.Primitives.Selector)page.FindName("ProjectBox");
                Render(new Window { Width = 1120, Height = 850, Content = page }, Path.Combine(output, "modules-page.png"), () =>
                {
                if (modulePicker.Items.Count != 18 || projectPicker.Items.Count != catalog.Projects.Count)
                    throw new InvalidOperationException("Inline module/project selection is incomplete.");
                foreach (var route in vm.Routes)
                {
                    modulePicker.SelectedItem = route;
                    foreach (var project in vm.Projects)
                    {
                        projectPicker.SelectedItem = project;
                        if (vm.SelectedRoute != route || vm.SelectedProject != project)
                            throw new InvalidOperationException("A project selection reset the chosen module.");
                    }
                }
                var last = catalog.Projects.Last();
                vm.ProjectFilter = last.Code ?? last.Name;
                if (projectPicker.Items.Count == 0 || projectPicker.Items.Count == catalog.Projects.Count
                    || vm.SelectedProject?.Matches(vm.ProjectFilter) != true)
                    throw new InvalidOperationException("Project search did not narrow the list to the selected match.");
                vm.ProjectFilter = "no-such-project-zz";
                if (projectPicker.Items.Count != 0 || vm.SelectedProject != null || !vm.NoProjectMatches || vm.LaunchCommand.CanExecute(null) && vm.SelectedProject != null)
                    throw new InvalidOperationException("An empty search still left a hidden project selected.");
                vm.ProjectFilter = "";
                if (projectPicker.Items.Count != catalog.Projects.Count) throw new InvalidOperationException("Clearing the search did not restore every project.");
                vm.SetProject(catalog.Projects.First(), catalog.Projects);
                vm.SelectedRoute = vm.Routes.First(route => route.Module.Id == "design");
                if (vm.Projects.Count != catalog.Projects.Count) throw new InvalidOperationException("Inline project-set selection is incomplete.");
                }, settle: true);
                var compact = new ModulesPage();
                Render(new Window { Width = 800, Height = 650, Content = compact }, Path.Combine(output, "modules-page-compact.png"), settle: true);
                app.Shutdown();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new InvalidOperationException("Dialog render check failed.", failure);
    }
    private static void Render(Window window, string path, Action? check = null, bool settle = false)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -30000; window.Top = -30000;
        window.Show(); window.UpdateLayout();
        check?.Invoke(); window.UpdateLayout();
        if (settle)
        {
            // let entrance motion (step ticks, staggered reveals) finish so the picture shows the resting state
            var frame = new System.Windows.Threading.DispatcherFrame();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
        int width = (int)Math.Ceiling(window.ActualWidth), height = (int)Math.Ceiling(window.ActualHeight);
        if (width < 600 || height < 400) throw new InvalidOperationException("Dialog layout is incomplete.");
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle((Brush)window.FindResource("SepPageBrush"), null, new Rect(0, 0, width, height));
            context.DrawRectangle(new VisualBrush(window) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, width, height));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(path)) encoder.Save(stream);
        window.Close();
    }
}
