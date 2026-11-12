using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using Aveva.ApplicationFramework.Presentation;
using SEP.PluginPanel;
using SEP.PluginPanel.Caf;
using SEP.PluginPanel.Model;
using SEP.PluginPanel.UI;
using Keys = System.Windows.Forms.Keys;

internal static class Program
{
    private static int passed;

    [STAThread]
    private static int Main()
    {
        try
        {
            Check("Unprotected checked-state feedback reproduces recursive execution", () =>
            {
                var command = Toggle();
                try { command.Execute(); } catch (InvalidOperationException) { }
                Require(command.Calls == 12, "The fixture must reproduce CAF's checked-state feedback.");
            });
            Check("Protected toggle executes once and retains the checked state", () =>
            {
                var command = Toggle();
                Require(CafCommandRunner.Run(command).Ok && command.Calls == 1 && command.Checked, "Toggle recurred.");
                Require(command.ExecuteOnCheckedChange, "The original setting was not restored.");
                Require(CafCommandRunner.Run(command).Ok && command.Calls == 2 && !command.Checked, "Second toggle failed.");
            });
            Check("Exceptions restore command configuration and remove the reentry handler", () =>
            {
                var command = new ToggleCommand { Fail = true };
                try { CafCommandRunner.Run(command); } catch (InvalidOperationException) { }
                Require(command.ExecuteOnCheckedChange, "Setting leaked after failure.");
                command.Fail = false;
                command.CancelableExecute();
                Require(command.Calls == 2, "Reentry handler leaked after failure.");
            });
            Check("Nested CAF execution is cancelled", () =>
            {
                var command = new ToggleCommand { Reenter = true };
                Require(CafCommandRunner.Run(command).Ok && command.Calls == 1, "Nested execution was not cancelled.");
            });
            Check("Disabled commands do not execute", () =>
            {
                var command = new ToggleCommand { Enabled = false };
                Require(!CafCommandRunner.Run(command).Ok && command.Calls == 0, "Disabled command executed.");
            });
            string previous = Environment.GetEnvironmentVariable("PMLLIB");
            try
            {
                foreach (string value in new[] { @"D:\Plugin\pml", @"D:\Plugin\pml\;D:\Other", @"(""D:/Plugin/pml"" D:\Other)", "D:\\Other\tD:\\Plugin\\pml" })
                {
                    Check("PMLLIB exact path: " + value, () =>
                    {
                        Environment.SetEnvironmentVariable("PMLLIB", value);
                        var card = Card(pml: @"D:\Plugin\pml");
                        StatusProbe.Evaluate(new[] { card });
                        Require(card.State == PluginState.Ready, card.StateDetail);
                    });
                }
                foreach (string value in new[] { @"D:\Plugin\pml-other", @"D:\Plugin\pml\child", @"D:\PrefixD:\Plugin\pml" })
                {
                    Check("PMLLIB rejects partial path: " + value, () =>
                    {
                        Environment.SetEnvironmentVariable("PMLLIB", value);
                        var card = Card(pml: @"D:\Plugin\pml");
                        StatusProbe.Evaluate(new[] { card });
                        Require(card.State == PluginState.NotLoaded, "Partial path was treated as loaded.");
                    });
                }
            }
            finally { Environment.SetEnvironmentVariable("PMLLIB", previous); }
            Check("Registered commands override mismatched package assembly names", () =>
            {
                var card = Card(addin: "Package.Filename", command: "Plugin.Show");
                StatusProbe.Evaluate(new[] { card }, key => true);
                Require(card.State == PluginState.Ready, card.StateDetail);
            });
            Check("A loaded assembly without its command is unavailable", () =>
            {
                var card = Card(addin: "mscorlib", command: "Plugin.Show");
                StatusProbe.Evaluate(new[] { card }, key => false);
                Require(card.State == PluginState.NotLoaded && card.StateDetail.Contains("Commands not registered"), "Missing command was hidden.");
                Require(!card.StateDetail.Contains("It was enabled after"), "An unproven startup cause was asserted.");
            });
            Check("Optional diagnostics do not mark a working launcher as unloaded", () =>
            {
                var card = Card(command: "Plugin.Show", featured: true);
                card.Actions.Add(new PanelAction(card, new ManifestAction { Id = "Diag", Kind = "command", Command = "Plugin.Diagnostics" }, false));
                StatusProbe.Evaluate(new[] { card }, key => key == "Plugin.Show");
                Require(card.State == PluginState.Ready && card.StateDetail.Contains("optional"), card.StateDetail);
                StatusProbe.Evaluate(new[] { card }, key => key == "Plugin.Diagnostics");
                Require(card.State == PluginState.NotLoaded, "A missing primary launcher was hidden.");
            });
            Check("Startup registration is pending, then becomes ready without a command click", () =>
            {
                var card = Card(command: "Plugin.Show");
                StatusProbe.Evaluate(new[] { card }, key => false, startupPending: true);
                Require(card.State == PluginState.Starting, "Startup was reported as a persistent load failure.");
                StatusProbe.Evaluate(new[] { card }, key => true, startupPending: true);
                Require(card.State == PluginState.Ready, "A newly registered command did not become ready.");
                StatusProbe.Evaluate(new[] { card }, key => false, startupPending: false);
                Require(card.State == PluginState.NotLoaded, "A persistent missing command stayed in startup state.");
            });
            Check("Single-line PML2 actions use macro parsing", () =>
            {
                Require(PmlInvocation.RequiresMacro(new[] { "call !!pasteCadAids()" }), "PML2 call was parsed as a raw command.");
                Require(PmlInvocation.RequiresMacro(new[] { "show !!equnozzle" }), "Lazy-loaded form was parsed as a raw command.");
                Require(PmlInvocation.RequiresMacro(new[] { "!value = 1", "$P $!value" }), "Multiple lines were not a macro.");
                Require(!PmlInvocation.RequiresMacro(new[] { "PML REHASH ALL" }), "Simple native command was unnecessarily wrapped.");
            });
            Check("A ribbon macro uses its registered native command and never replays a failure", () =>
            {
                string root = TempDir();
                using (var store = new PanelStore(Path.Combine(root, "manifest.json"), Path.Combine(root, "user.json")))
                {
                    var host = new Host { Result = RunResult.Failure("bounded native failure") };
                    var vm = new PanelViewModel(store, host, new ShortcutFilter());
                    var card = Card();
                    var action = new PanelAction(card, new ManifestAction { Id = "Paste", Kind = "macro", Command = "call !!paste()", NativeCommand = "Native.Paste" }, false);
                    vm.Cards.Add(card);
                    vm.Run(action); Pump();
                    Require(host.Calls == 1 && host.LastKind == "command" && host.LastCommand == "Native.Paste", "Native failure replayed the raw macro or bypassed CAF.");
                    vm.Close();
                }
            });
            Check("Custom macros do not reuse a package ribbon command", () =>
            {
                string root = TempDir();
                using (var store = new PanelStore(Path.Combine(root, "manifest.json"), Path.Combine(root, "user.json")))
                {
                    var host = new Host(); var vm = new PanelViewModel(store, host, new ShortcutFilter()); var card = Card();
                    vm.Cards.Add(card);
                    vm.Run(new PanelAction(card, new ManifestAction { Id = "Custom", Kind = "macro", Command = "show !!custom", NativeCommand = "Native.Show" }, true)); Pump();
                    Require(host.Calls == 1 && host.LastKind == "macro" && host.LastCommand == "show !!custom", "Custom macro was replaced by a native command.");
                    vm.Close();
                }
            });
            Check("Visible panel refreshes late startup registrations and stops polling on close", () =>
            {
                string root = TempDir();
                using (var store = new PanelStore(Path.Combine(root, "manifest.json"), Path.Combine(root, "user.json")))
                {
                    bool available = false;
                    var host = new Host { CommandAvailable = key => available };
                    var vm = new PanelViewModel(store, host, new ShortcutFilter()); vm.Reload();
                    var card = Card(command: "Plugin.Show"); vm.Cards.Add(card); vm.IsPanelVisible = true; vm.RefreshStatus(force: true);
                    Require(card.State == PluginState.Starting, "Startup fixture did not begin pending.");
                    var timer = (DispatcherTimer)typeof(PanelViewModel).GetField("_statusTimer", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(vm);
                    timer.Interval = TimeSpan.FromMilliseconds(1); available = true;
                    var frame = new DispatcherFrame();
                    var deadline = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                    deadline.Tick += (sender, args) => { deadline.Stop(); frame.Continue = false; };
                    deadline.Start(); Dispatcher.PushFrame(frame);
                    Require(card.State == PluginState.Ready, "Visible panel retained a stale startup dot.");
                    vm.Close(); Require(!timer.IsEnabled, "Status timer survived panel shutdown.");
                }
            });
            Check("Queued and nested clicks execute only once", () =>
            {
                string testRoot = Path.Combine(Path.GetTempPath(), "sep-check-" + Guid.NewGuid().ToString("N"));
                using (var store = new PanelStore(Path.Combine(testRoot, "manifest.json"), Path.Combine(testRoot, "user.json")))
                {
                    var host = new Host();
                    var vm = new PanelViewModel(store, host, new ShortcutFilter());
                    var card = Card(command: "Plugin.Show");
                    vm.Cards.Add(card);
                    host.OnRun = () => vm.Run(card.Actions[0]);
                    vm.Run(card.Actions[0]);
                    vm.Run(card.Actions[0]);
                    var frame = new DispatcherFrame();
                    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
                    Dispatcher.PushFrame(frame);
                    Require(host.Calls == 1, "Clicks queued duplicate execution.");
                }
            });
            Check("A manifest being rewritten keeps the plug-ins read before", () =>
            {
                string root = TempDir(), manifest = Path.Combine(root, "manifest.json");
                File.WriteAllText(manifest, Manifest);
                using (var store = new PanelStore(manifest, Path.Combine(root, "user.json")))
                {
                    store.Load();
                    var first = store.Manifest;
                    foreach (string partial in new[] { "", "{\"plugins\":[" })
                    {
                        File.WriteAllText(manifest, partial);
                        store.Load();
                        Require(ReferenceEquals(first, store.Manifest) && store.LoadError == null, "Plug-ins dropped while the manifest was rewritten.");
                    }
                    File.Delete(manifest);
                    store.Load();
                    Require(store.Manifest == null, "A removed manifest still lists plug-ins.");
                }
            });
            Check("Bar flyout separator resolves a brush in the active theme", () =>
            {
                string root = TempDir();
                using (var store = new PanelStore(Path.Combine(root, "manifest.json"), Path.Combine(root, "user.json")))
                {
                    var vm = new PanelViewModel(store, new Host(), new ShortcutFilter());
                    var view = new BarView(vm);
                    var method = typeof(BarView).GetMethod("Separator", BindingFlags.NonPublic | BindingFlags.Instance);
                    var divider = (System.Windows.Controls.Border)method.Invoke(view, null);
                    Require(divider.Background != null, "The command menu separator has no brush.");
                    vm.Close();
                }
            });
            Check("The customize page paints its segmented control in both themes", () =>
            {
                string root = TempDir();
                using (var store = new PanelStore(Path.Combine(root, "manifest.json"), Path.Combine(root, "user.json")))
                {
                    var vm = new PanelViewModel(store, new Host(), new ShortcutFilter());
                    vm.Cards.Add(Card(command: "Plugin.Show"));
                    var view = new PanelView(vm);
                    var window = new System.Windows.Window
                    {
                        Width = 420, Height = 700, Left = -4000, Top = -4000, ShowInTaskbar = false, ShowActivated = false,
                        WindowStyle = System.Windows.WindowStyle.None, Content = view,
                    };
                    try
                    {
                        window.Show();
                        vm.IsCustomizing = true;
                        int segments = 0;
                        foreach (string theme in new[] { Theme.Light, Theme.Dark })
                        {
                            vm.Theme = theme;
                            var palette = Theme.Build(theme);
                            Pump();
                            view.UpdateLayout();
                            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(420, 700, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                            bitmap.Render(view);
                            Pump();
                            var radios = Descendants(view).OfType<System.Windows.Controls.RadioButton>().ToList();
                            segments = radios.Count;
                            foreach (var radio in radios)
                            {
                                var on = radio.Template.FindName("On", radio) as System.Windows.Controls.Border;
                                Require(on != null && on.Background is System.Windows.Media.SolidColorBrush, "A segment has no brush.");
                                Require(Equals(on.Background, palette["Segment"]), "A segment does not use the Segment colour of " + theme + ".");
                            }
                        }
                        Require(segments > 0, "The customize page showed no segmented control, so nothing was painted.");
                    }
                    finally
                    {
                        window.Close();
                        vm.Close();
                    }
                }
            });
            Check("No view resource hides a palette token (E3D treats the resulting cast error as fatal)", () =>
            {
                // A view's own key wins over the merged palette, so {DynamicResource Name} would get a Style for a Brush
                // property, which only throws when the element is painted.
                string root = TempDir();
                using (var store = new PanelStore(Path.Combine(root, "manifest.json"), Path.Combine(root, "user.json")))
                {
                    var vm = new PanelViewModel(store, new Host(), new ShortcutFilter());
                    var views = new System.Windows.FrameworkElement[] { new PanelView(vm), new BarView(vm) };
                    var palette = Theme.Build(vm.Theme);
                    foreach (var view in views)
                    {
                        var hidden = palette.Keys.Cast<object>().Where(key => !Equals(view.Resources[key], palette[key])).ToList();
                        Require(hidden.Count == 0, view.GetType().Name + " hides palette tokens: " + string.Join(", ", hidden));
                    }
                    vm.Close();
                }
            });
            Check("Nothing is saved before the panel has read your layout", () =>
            {
                string root = TempDir(), user = Path.Combine(root, "user.json");
                File.WriteAllText(Path.Combine(root, "manifest.json"), Manifest);
                using (var store = new PanelStore(Path.Combine(root, "manifest.json"), user))
                {
                    new PanelViewModel(store, new Host(), new ShortcutFilter()).Close();
                    Require(!File.Exists(user), "An unread layout was overwritten.");
                }
            });
            Check("Search and status refreshes keep the card lists; pins reorder results", () =>
            {
                string root = TempDir();
                File.WriteAllText(Path.Combine(root, "manifest.json"), Manifest);
                using (var store = new PanelStore(Path.Combine(root, "manifest.json"), Path.Combine(root, "user.json")))
                {
                    var vm = new PanelViewModel(store, new Host(), new ShortcutFilter());
                    vm.Reload();
                    var shown = vm.ShownCards;
                    var bar = vm.BarPlugins;
                    var raised = new List<string>();
                    vm.PropertyChanged += (s, e) => raised.Add(e.PropertyName);
                    // both captions merely contain "o": the pinned one goes first
                    vm.SearchText = "o";
                    Require(vm.SearchResults.Select(a => a.Id).SequenceEqual(new[] { "plot", "replot" }), "Unexpected search results.");
                    vm.TogglePin(vm.SearchResults[1]);
                    Require(vm.SearchResults[0].Id == "replot", "A pinned command does not lead the results.");
                    vm.SearchText = string.Empty;
                    vm.RefreshStatus();
                    Require(ReferenceEquals(shown, vm.ShownCards) && ReferenceEquals(bar, vm.BarPlugins), "Card lists were rebuilt (the cards replay their entrance).");
                    Require(!raised.Contains(nameof(PanelViewModel.ShownCards)) && !raised.Contains(nameof(PanelViewModel.ReadyCount)), "Unrelated lists or a recent status check were refreshed.");
                }
            });
            Check("Both themes define the same tokens, each a #RRGGBB or #AARRGGBB colour", () =>
            {
                // a token only one theme has leaves the views' DynamicResources unresolved after a theme switch
                var light = Palette("LightColors");
                var dark = Palette("DarkColors");
                var odd = light.Keys.Except(dark.Keys).Concat(dark.Keys.Except(light.Keys)).ToList();
                Require(odd.Count == 0, "Token in one theme only: " + string.Join(", ", odd));
                var bad = light.Concat(dark).Where(p => !Regex.IsMatch(p.Value, "^#([0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$")).Select(p => p.Key).ToList();
                Require(bad.Count == 0, "Malformed colour: " + string.Join(", ", bad));
                foreach (string key in new[] { "Page", "Surface", "Surface2", "Border", "Text", "Text2", "Text3", "Accent", "AccentSoft", "Success", "Warning", "Danger", "ToastOk", "ToastError", "BrandStart", "BrandEnd" })
                    Require(light.ContainsKey(key), "Token the views need is missing: " + key);
            });
            Console.WriteLine($"PASS: {passed} checks (CAF API and simulated feedback; native E3D acceptance remains separate).");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private const string Manifest = "{\"plugins\":[{\"name\":\"Plot\",\"actions\":[" +
        "{\"id\":\"plot\",\"caption\":\"Plot\",\"command\":\"q var\",\"featured\":true}," +
        "{\"id\":\"replot\",\"caption\":\"Replot\",\"command\":\"q var\"}]},{\"name\":\"Other\",\"mode\":\"status\"}]}";

    private static Dictionary<string, string> Palette(string field) =>
        (Dictionary<string, string>)typeof(Theme).GetField(field, BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);

    /// <summary>Lets the dispatcher finish layout and painting; what they throw surfaces here, as in E3D.</summary>
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject parent)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }

    private static string TempDir()
    {
        string root = Path.Combine(Path.GetTempPath(), "sep-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static ToggleCommand Toggle()
    {
        var command = new ToggleCommand();
        // Attach only the feedback executor: Command.AttachExecutor also requires a running CAF service resolver.
        var field = typeof(Command).GetField("attachedExecutors", BindingFlags.Instance | BindingFlags.NonPublic);
        ((List<CommandExecutor>)field.GetValue(command)).Add(new FeedbackExecutor(command));
        return command;
    }

    private static PluginCard Card(string addin = null, string pml = null, string command = null, bool featured = false)
    {
        var card = new PluginCard(new ManifestPlugin { Name = "Test", Addins = addin == null ? null : new List<string> { addin }, PmlPaths = pml == null ? null : new List<string> { pml } });
        if (command != null) card.Actions.Add(new PanelAction(card, new ManifestAction { Id = "Show", Kind = "command", Command = command, Caption = "Show", Featured = featured }, false));
        return card;
    }

    private static void Require(bool ok, string detail) { if (!ok) throw new Exception(detail); }
    private static void Check(string name, Action check) { check(); passed++; Console.WriteLine("PASS " + name); }

    private sealed class ToggleCommand : Command
    {
        public int Calls;
        public bool Fail, Reenter;
        public override void Execute()
        {
            Calls++;
            if (Fail || Calls >= 12) throw new InvalidOperationException("Bounded feedback reproduction.");
            Checked = !Checked;
            if (Reenter) CancelableExecute();
        }
    }

    private sealed class FeedbackExecutor : CommandExecutor
    {
        private readonly Command command;
        private bool value;
        public FeedbackExecutor(Command command) : base(true) { this.command = command; }
        protected override string IdentityDisplay => "Checked-state feedback";
        public override bool Checked
        {
            get => value;
            set { if (this.value == value) return; this.value = value; if (command.ExecuteOnCheckedChange) command.CancelableExecute(); }
        }
        public override bool Enabled { get; set; }
        public override bool Visible { get; set; }
        public override object Value { set { } }
        public override int SelectedIndex { set { } }
        public override ArrayList List { set { } }
        public override void Select() { }
        public override void SetProperty(string property, object value) { }
    }

    private sealed class Host : IPanelHost
    {
        public int Calls;
        public Action OnRun;
        public string LastKind, LastCommand;
        public RunResult Result;
        public Func<string, bool> CommandAvailable;
        public RunResult Run(string kind, string command) { Calls++; LastKind = kind; LastCommand = command; OnRun?.Invoke(); return Result ?? RunResult.Success(); }
        public bool HasCommand(string key) => CommandAvailable == null || CommandAvailable(key);
        public void TogglePanel(bool focusSearch) { }
        public void ShowPanel() { }
        public void ToggleBar(bool focusSearch) { }
        public IReadOnlyDictionary<Keys, string> E3dShortcuts() => new Dictionary<Keys, string>();
    }
}
