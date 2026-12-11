using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace Triplex;

public partial class MainWindow : Window
{
    readonly Dictionary<string, string> state = Core.LoadState();
    Hardware hw = null!;
    Preset preset = null!;
    bool loading = true;
    bool onHdd;
    bool syncing; // the controls are being set from the preset, not by the player
    Release? latest; // the fork's newest release, when it could be read

    /// Selects the item whose Tag is `tag`; an unknown value (a hand-edited file) selects nothing.
    static void Select(System.Windows.Controls.ComboBox box, string tag) =>
        box.SelectedItem = box.Items.Cast<System.Windows.Controls.ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag);

    void AdvancedChanged(object sender, RoutedEventArgs e)
    {
        if (loading || syncing || hw == null) return;
        if (sender is System.Windows.Controls.ComboBox { SelectedItem: System.Windows.Controls.ComboBoxItem { Tag: string tag } } box)
            state[box == ResBox ? "o_res" : box == UpBox ? "o_mode" : box == FpsBox ? "o_fps" : "o_budget"] = tag;
        ApplyLook(state.GetValueOrDefault("look", "stable"), force: false);
    }

    void SharpChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (loading || syncing || hw == null) return;
        state["o_sharp"] = SharpSlider.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        ApplyLook(state.GetValueOrDefault("look", "stable"), force: false);
    }

    void MenuKeyChanged(object sender, RoutedEventArgs e)
    {
        if (loading || syncing) return;
        if (MenuKeyBox.SelectedItem is System.Windows.Controls.ComboBoxItem { Tag: string key })
        {
            state["menu_key"] = key;
            Core.SaveState(state);
            Say($"Menu en jeu : touche {key.Replace("INSERT", "Inser").Replace("HOME", "Origine").Replace("END", "Fin")} au prochain lancement.");
        }
    }

    void SkipIntroChanged(object sender, RoutedEventArgs e)
    {
        if (loading || syncing) return;
        state["skipintro"] = SkipIntro.IsChecked == true ? "1" : "0";
        Core.SaveState(state);
    }

    void BorderlessChanged(object sender, RoutedEventArgs e)
    {
        if (loading || syncing) return;
        state["borderless"] = Borderless.IsChecked == true ? "1" : "0";
        Core.SaveState(state);
    }

    void ResetAdvanced(object sender, RoutedEventArgs e)
    {
        foreach (var k in state.Keys.Where(k => k.StartsWith("o_")).ToList()) state.Remove(k);
        state.Remove("console");
        if (hw != null) ApplyLook(state.GetValueOrDefault("look", "stable"), force: true);
    }

    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await Prepare();
    }

    void Say(string status, string details = "", double? progress = null)
    {
        Status.Text = status;
        Status.Foreground = (Brush)FindResource("Warn");
        Details.Text = details;
        Bar.IsIndeterminate = progress == null;
        if (progress is double p) Bar.Value = p;
    }

    async Task Prepare()
    {
        try
        {
            hw = Core.DetectHardware();
            HwText.Text = hw.Short;
            UpLabel.Text = Core.UpscalerFor(hw) == "dlss" ? "Upscaler NVIDIA DLSS" : "Upscaler AMD FSR";
            if (!Core.TriplexBuild(hw))
            {
                // the official NVIDIA build has no LARP_MENU_KEY: the menu stays on F10
                MenuKeyBox.IsEnabled = false;
                MenuKeyBox.ToolTip = "Seulement avec la version AMD de Triplex : la version NVIDIA officielle garde F10";
            }
            WebhookBox.Text = state.GetValueOrDefault("crash_webhook", "");
            PseudoBox.Text = state.GetValueOrDefault("pseudo", "");
            AutoSend.IsChecked = state.GetValueOrDefault("crash_send") == "always";

            Say("Recherche de la dernière version de CNF…");
            Release? rel = null;
            try { rel = await Core.LatestRelease(hw); }
            catch (Exception) { }
            bool installed = File.Exists(Path.Combine(Core.LarpDir, "bin", "larp.exe"));
            if (rel != null)
            {
                NewsTitle.Text = rel.Name;
                NewsBody.Text = rel.Notes.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#') && !l.StartsWith('|'))?.Replace("`", "").Replace("**", "") ?? "";
                latest = rel;
                if (!installed)
                {
                    await InstallLarp(rel);
                    installed = true;
                }
                // a newer fork release (CNF or the launcher) waits for the player's click
                else if (state.GetValueOrDefault("version") != rel.Tag) // a launcher built here differs from the release's: only a newer release asks
                {
                    UpdateBtn.Visibility = Visibility.Visible;
                    NewsTitle.Text = "Nouvelle version : " + rel.Name;
                }
            }
            else NewsTitle.Text = "Pas de connexion : version installée gardée";
            if (!installed) { Say("Impossible de télécharger CNF. Vérifie ta connexion internet, puis relance le launcher."); return; }
            Kicker.Text = state.GetValueOrDefault("version", "");

            var dir = Core.GameDir();
            if (dir == null)
            {
                Say("Recherche du jeu sur tes disques…", "Ça peut prendre une minute");
                dir = await Task.Run(() => Core.FindGame(CancellationToken.None));
                if (dir == null)
                {
                    Say("Jeu introuvable. Clique sur « Choisir le dossier du jeu » et montre le dossier du jeu.");
                    PickGameBtn.Visibility = Visibility.Visible;
                    return;
                }
                Core.SetGameDir(dir);
            }
            GameDirText.Text = dir;
            onHdd = await Task.Run(() => Core.OnHdd(dir)) == true;
            ApplyLook(state.GetValueOrDefault("look", "stable"), force: !state.ContainsKey("applied"));
            Ready();
            if (Core.Running()) { PlayBtn.IsEnabled = false; Say("Le jeu est déjà lancé."); }
            else if (state.GetValueOrDefault("pending") == "1") RecordSession(); // a game ended while the launcher was closed
        }
        catch (Exception e)
        {
            Say("Un problème est survenu : " + e.Message);
        }
        finally { loading = false; }
    }

    void ApplyLook(string look, bool force)
    {
        preset = Core.Pick(hw, look, state.GetValueOrDefault("console", "auto"));
        // the advanced settings the player changed win over the look's
        if (state.TryGetValue("o_res", out var res)) preset = preset with { Resolution = res };
        if (state.TryGetValue("o_mode", out var mode)) preset = mode == "off" ? preset with { Upscaler = "off" } : preset with { Mode = mode, Upscaler = Core.UpscalerFor(hw) };
        if (state.TryGetValue("o_sharp", out var sharp)) preset = preset with { Sharpening = sharp };
        if (state.TryGetValue("o_fps", out var fps) && int.TryParse(fps, out var f)) preset = preset with { Fps = f };
        if (state.TryGetValue("o_budget", out var budget) && int.TryParse(budget, out var b)) preset = preset with { Budget = b };
        syncing = true;
        (preset.Name switch { "belle" => LookBelle, "fluide" => LookFluide, _ => LookStable }).IsChecked = true;
        (preset.SeriesS ? ConsoleS : ConsoleX).IsChecked = true;
        (state.GetValueOrDefault("prompts") switch { "xbox" => PromptsXbox, "ps" => PromptsPs, "keys" => PromptsKeys, _ => PromptsAuto }).IsChecked = true;
        SkipIntro.IsChecked = state.GetValueOrDefault("skipintro", "1") == "1";
        Borderless.IsChecked = state.GetValueOrDefault("borderless", "1") == "1";
        Select(MenuKeyBox, state.GetValueOrDefault("menu_key", "F10"));
        Select(ResBox, preset.Resolution);
        Select(UpBox, preset.Upscaler == "off" ? "off" : preset.Mode);
        Select(FpsBox, preset.Fps.ToString());
        Select(BudgetBox, preset.Budget.ToString());
        SharpSlider.Value = double.Parse(preset.Sharpening, System.Globalization.CultureInfo.InvariantCulture);
        SharpText.Text = $"Netteté : {preset.Sharpening}";
        syncing = false;
        if (force || state.GetValueOrDefault("applied") != preset.Summary)
        {
            Core.Apply(preset);
            state["applied"] = preset.Summary;
        }
        state["look"] = preset.Name;
        Core.SaveState(state);
        Details.Text = (hw.Gpu + " · " + preset.Summary).ToUpperInvariant();
        ShowGauges();
    }

    async Task InstallLarp(Release rel)
    {
        // the zip in place already (a release that changes only the other card's zip): nothing to download or rebuild
        if (rel.Sha256 is string sha && state.GetValueOrDefault("zip_sha") == sha && File.Exists(Path.Combine(Core.LarpDir, "bin", "larp.exe")))
        {
            state["version"] = rel.Tag;
            Core.SaveState(state);
            return;
        }
        Say($"Téléchargement de CNF {rel.Tag}…", "Environ 130 Mo · tes sauvegardes et réglages sont gardés", 0);
        await Core.Install(rel, new Progress<double>(p => Say($"Téléchargement de CNF {rel.Tag}… {p:P0}", "Environ 130 Mo · tes sauvegardes et réglages sont gardés", p)));
        state["version"] = rel.Tag;
        if (rel.Sha256 != null) state["zip_sha"] = rel.Sha256; else state.Remove("zip_sha");
        state["compiled"] = "0"; // a new larp.exe rebuilds the shader cache: say so instead of "PRÊT À JOUER"
        Core.SaveState(state);
    }

    async void UpdateClick(object sender, RoutedEventArgs e)
    {
        if (latest is not Release rel) return;
        if (Core.Running()) { Say("Ferme le jeu avant de mettre à jour."); return; }
        UpdateBtn.IsEnabled = PlayBtn.IsEnabled = false;
        try
        {
            if (state.GetValueOrDefault("version") != rel.Tag) await InstallLarp(rel);
            Kicker.Text = rel.Tag;
            if (Core.LauncherOutdated(rel))
            {
                Say("Mise à jour du launcher…", "Il se relance tout seul", 0);
                await Core.UpdateLauncher(rel, new Progress<double>(p => Say($"Mise à jour du launcher… {p:P0}", "Il se relance tout seul", p)));
                Application.Current.Shutdown();
                return;
            }
            UpdateBtn.Visibility = Visibility.Collapsed;
            NewsTitle.Text = rel.Name;
            if (preset != null) { ApplyLook(state.GetValueOrDefault("look", "stable"), force: true); Ready(); }
            else Say("Mis à jour.");
        }
        catch (Exception ex)
        {
            Say("Mise à jour impossible : " + ex.Message);
            UpdateBtn.IsEnabled = true;
            PlayBtn.IsEnabled = preset != null;
        }
    }

    void Ready()
    {
        PickGameBtn.Visibility = Visibility.Collapsed;
        PlayBtn.IsEnabled = true;
        Lead.Text = onHdd
            ? "Ton jeu est sur un disque dur (HDD) : chargements longs et textures en retard. Copie le jeu sur un SSD, puis Réglages › « Changer le dossier »."
            : "";
        Say(state.GetValueOrDefault("compiled") == "1" ? "PRÊT À JOUER" : "PRÊT · le premier lancement prépare les shaders (10 à 60 min, une seule fois)", (hw.Gpu + " · " + preset.Summary).ToUpperInvariant(), 0);
        ShowGauges();
        Status.Foreground = (Brush)FindResource(state.GetValueOrDefault("compiled") == "1" ? "Good" : "Warn");
        if (state.TryGetValue("last", out var last)) LastText.Text = last;
        PlayBtn.Focus();
    }

    void PlayClick(object sender, RoutedEventArgs e)
    {
        PlayBtn.IsEnabled = false;
        state["pending"] = "1";
        Core.SaveState(state);
        int total = 0;
        bool world = false;
        Say("Lancement du jeu…");
        try
        {
            Core.Play(preset, state.GetValueOrDefault("menu_key", "F10"), state.GetValueOrDefault("prompts", "auto"), state.GetValueOrDefault("skipintro", "1") == "1", state.GetValueOrDefault("borderless", "1") == "1", line => Dispatcher.BeginInvoke(() =>
            {
                if (world) return;
                if (Core.WorldReached(line))
                {
                    world = true;
                    Say("En ville ! Bon jeu.", preset.Summary, 1);
                }
                else if (Core.TitleReady(line))
                {
                    Say("Shaders prêts. Clique dans la fenêtre du jeu, puis appuie sur Entrée (ou A à la manette).", "La ville se charge ensuite en 1 à 3 minutes", 1);
                    state["compiled"] = "1";
                    Core.SaveState(state);
                }
                else if (Core.PipelinesLeft(line) is int left && left > 0)
                {
                    total = Math.Max(total, left);
                    double done = 1 - (double)left / total;
                    Say($"Préparation des shaders : {done:P0}", $"{left} restants · une seule fois, ne ferme pas le jeu", done);
                    ShowGauges(done);
                }
            }), code => Dispatcher.BeginInvoke(() => { Ready(); RecordSession(code); }));
        }
        catch (Exception ex)
        {
            Say("Le jeu n'a pas pu démarrer : " + ex.Message);
            PlayBtn.IsEnabled = true;
        }
    }

    /// Reads the last log, keeps a dated copy of it and shows its summary.
    void RecordSession(int exitCode = 0)
    {
        state.Remove("pending");
        if (!File.Exists(Core.LastLog)) { Core.SaveState(state); return; }
        var s = Core.Summarize(Core.ReadLog(Core.LastLog).ToList(), exitCode);
        var when = File.GetLastWriteTime(Core.LastLog);
        File.Copy(Core.LastLog, Path.Combine(Core.LogsDir, $"play-{when:yyyyMMdd-HHmm}.log"), true);
        if (s.ReachedWorld) state["compiled"] = "1";
        if (s.ReachedWorld && s.AvgFps > 0) state["last_fps"] = s.AvgFps.ToString(System.Globalization.CultureInfo.InvariantCulture);
        state["last"] = s.Crashed ? $"{when:dd/MM HH:mm} · plantage ({s.Why})"
            : s.ReachedWorld ? $"{when:dd/MM HH:mm} · {s.AvgFps:0} fps en moyenne · aucun plantage" : $"{when:dd/MM HH:mm} · arrêtée avant d'entrer en jeu";
        Core.SaveState(state);
        LastText.Text = state["last"];
        ShowGauges();
        if (s.Crashed) _ = OfferReport(s);
    }

    /// After a crash: sends the report if a link is set (asking first unless "sans me demander").
    async Task OfferReport(Session s)
    {
        if (Core.Webhook(state) == null)
        {
            Say("Le jeu a planté. Clique sur Réglages › « Mes journaux (zip) » et envoie le fichier à Triplex.");
            return;
        }
        if (state.GetValueOrDefault("crash_send") != "always"
            && MessageBox.Show(this, "Le jeu a planté (" + s.Why + ").\n\nEnvoyer le rapport à Triplex ?\nIl contient les journaux du jeu, tes réglages, ta carte et ton processeur.",
                "Rapport de plantage", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            Say("Le jeu a planté. Rapport non envoyé.");
            return;
        }
        await Send($"💥 **Plantage** chez **{Pseudo()}** · {s.Why} · {hw?.Short} · {Core.Build()}", "Rapport de plantage envoyé à Triplex.");
    }

    string Pseudo() => state.GetValueOrDefault("pseudo") is { Length: > 0 } p ? p : "un joueur";

    async Task Send(string text, string done)
    {
        string? zip = null;
        try
        {
            Say("Envoi du rapport à Triplex…");
            zip = await Task.Run(Core.CrashZip);
            await Core.SendReport(Core.Webhook(state)!, zip, text);
            Say(done);
        }
        catch (Exception ex) { Say("Rapport non envoyé : " + ex.Message + ". Utilise « Mes journaux (zip) » à la place."); }
        finally { if (zip != null) try { File.Delete(zip); } catch { } }
    }

    bool StoreReports()
    {
        var hook = WebhookBox.Text.Trim();
        if (hook.Length > 0 && !Core.ValidWebhook(hook)) { Say("Ce lien n'est pas un lien d'envoi Discord. Recopie celui que Triplex t'a donné."); return false; }
        if (hook.Length > 0) state["crash_webhook"] = hook; else state.Remove("crash_webhook");
        state["pseudo"] = PseudoBox.Text.Trim();
        state["crash_send"] = AutoSend.IsChecked == true ? "always" : "ask";
        Core.SaveState(state);
        return true;
    }

    void SaveReports(object sender, RoutedEventArgs e)
    {
        if (StoreReports()) Say(Core.Webhook(state) != null ? "Rapports de plantage activés." : "Rapports de plantage désactivés : rien ne sera envoyé.");
    }

    async void TestReport(object sender, RoutedEventArgs e)
    {
        if (!StoreReports()) return;
        if (Core.Webhook(state) == null) { Say("Colle d'abord le lien d'envoi donné par Triplex."); return; }
        TestSendBtn.IsEnabled = false;
        await Send($"🧪 Test d'envoi de **{Pseudo()}** · {hw?.Short} · {Core.Build()}", "Test envoyé : Triplex doit voir le message sur son Discord.");
        TestSendBtn.IsEnabled = true;
    }

    void ConsoleChanged(object sender, RoutedEventArgs e)
    {
        if (loading || hw == null) return;
        state["console"] = sender == ConsoleX ? "x" : "s";
        ApplyLook(state.GetValueOrDefault("look", "stable"), force: false);
    }

    void PromptsChanged(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        state["prompts"] = sender == PromptsXbox ? "xbox" : sender == PromptsPs ? "ps" : sender == PromptsKeys ? "keys" : "auto";
        Core.SaveState(state);
    }

    void PackLogs(object sender, RoutedEventArgs e)
    {
        try
        {
            var zip = Core.PackLogs();
            Process.Start("explorer.exe", $"/select,\"{zip}\"");
            Say("Journaux prêts dans le dossier des journaux : " + Path.GetFileName(zip) + ". Envoie ce fichier à Triplex.");
        }
        catch (Exception ex) { Say("Journaux non préparés : " + ex.Message); }
    }

    void LookChanged(object sender, RoutedEventArgs e)
    {
        if (loading || hw == null) return;
        ApplyLook(sender == LookBelle ? "belle" : sender == LookFluide ? "fluide" : "stable", force: false);
    }

    void PickGame(object sender, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = "Le dossier du jeu (celui qui contient " + Core.GameExe + ")" };
        if (d.ShowDialog(this) != true) return;
        if (!File.Exists(Path.Combine(d.FolderName, Core.GameExe)))
        {
            Say("Ce n'est pas le bon dossier : il doit contenir " + Core.GameExe + ".");
            PickGameBtn.Visibility = Visibility.Visible;
            return;
        }
        Core.SetGameDir(d.FolderName);
        GameDirText.Text = d.FolderName;
        if (hw != null && preset == null) ApplyLook(state.GetValueOrDefault("look", "stable"), force: true);
        if (preset != null) Ready();
    }

    void NavChanged(object sender, RoutedEventArgs e)
    {
        if (PagePlay == null) return; // the first tab's Checked fires while the window is being built
        bool play = sender == TabPlay;
        PagePlay.Visibility = play ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = play ? Visibility.Collapsed : Visibility.Visible;
    }

    async void CheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        CheckBtn.IsEnabled = false;
        var info = Details.Text; // the summary line stays while the status changes
        Say("Recherche d'une mise à jour sur GitHub…", info);
        try
        {
            var rel = await Core.LatestRelease(hw);
            if (rel == null) Say("Aucune version trouvée sur le fork.");
            else if (state.GetValueOrDefault("version") == rel.Tag) { Say($"Tu as déjà la dernière version : {rel.Tag}.", info, 0); Status.Foreground = (Brush)FindResource("Good"); }
            else
            {
                latest = rel;
                NewsTitle.Text = "Nouvelle version : " + rel.Name;
                UpdateBtn.Visibility = Visibility.Visible;
                TabPlay.IsChecked = true;
                Say($"Mise à jour disponible : {rel.Tag}. Clique sur MISE À JOUR.", info, 0);
            }
        }
        catch (Exception ex) { Say("Recherche impossible : " + ex.Message, info); }
        finally { CheckBtn.IsEnabled = true; }
    }

    void OpenSettings(object s, RoutedEventArgs e) => TabSettings.IsChecked = true;

    /// A gauge: an arc of 270 degrees open at the bottom, `frac` of it drawn over its track.
    static void Gauge(System.Windows.Shapes.Path back, System.Windows.Shapes.Path fg, double frac)
    {
        var host = (FrameworkElement)back.Parent;
        double size = host.Width, r = size / 2 - back.StrokeThickness, c = size / 2;
        Geometry Arc(double f)
        {
            f = Math.Clamp(f, 0, 1);
            if (f <= 0) return Geometry.Empty;
            double a0 = 135 * Math.PI / 180, a1 = (135 + 270 * f) * Math.PI / 180;
            var start = new Point(c + r * Math.Cos(a0), c + r * Math.Sin(a0));
            var end = new Point(c + r * Math.Cos(a1), c + r * Math.Sin(a1));
            var fig = new PathFigure { StartPoint = start, IsClosed = false };
            fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, 270 * f > 180, SweepDirection.Clockwise, true));
            return new PathGeometry([fig]);
        }
        back.Data = Arc(1);
        fg.Data = Arc(frac);
    }

    /// The play page's gauges and display card, from the preset and the last game.
    void ShowGauges(double? shaders = null)
    {
        if (preset == null) return;
        ShowRes.Text = $"{preset.Resolution.Replace("x", "×")} · {preset.Fps} i/s";
        ShowUp.Text = (preset.Upscaler == "off" ? "Upscaler du jeu" : preset.UpscalerName + " " + UpBox.Items.Cast<System.Windows.Controls.ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == preset.Mode)?.Content?.ToString()?.Replace(" (conseillé)", "")) + (preset.SeriesS ? " · Series S" : " · Series X");
        GaugeLeftValue.Text = preset.Budget > 0 ? $"{preset.Budget}" : "AUTO";
        Gauge(GaugeLeftBack, GaugeLeft, preset.Budget > 0 ? preset.Budget / 6236.0 : 1); // 6236 MB: the game's own as a Series X
        double fps = double.TryParse(state.GetValueOrDefault("last_fps"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) ? f
            : System.Text.RegularExpressions.Regex.Match(state.GetValueOrDefault("last", ""), @"(\d+) fps") is { Success: true } m ? double.Parse(m.Groups[1].Value) : 0; // a "last" line from before last_fps
        GaugeMidValue.Text = fps > 0 ? $"{fps:0}" : "--";
        GaugeMidMax.Text = preset.Fps.ToString();
        Gauge(GaugeMidBack, GaugeMid, fps / preset.Fps);
        double ready = shaders ?? (state.GetValueOrDefault("compiled") == "1" ? 1 : 0);
        GaugeRightValue.Text = $"{ready * 100:0} %";
        Gauge(GaugeRightBack, GaugeRight, ready);
    }

    void OpenHelp(object s, RoutedEventArgs e) => Process.Start(new ProcessStartInfo($"https://github.com/{Core.Repo}/releases/latest") { UseShellExecute = true });
    void OpenLogs(object s, RoutedEventArgs e) { Directory.CreateDirectory(Core.LogsDir); Process.Start(new ProcessStartInfo(Core.LogsDir) { UseShellExecute = true }); }
    void Drag(object s, MouseButtonEventArgs e) { if (e.ChangedButton == MouseButton.Left) DragMove(); }
    void MinWin(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void CloseWin(object s, RoutedEventArgs e) => Close();
}
