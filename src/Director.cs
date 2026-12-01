using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace QPortalDirector
{
    /* cuore del programma: due finestre (regia + uscita) con lo stesso motore WebView2,
       la pagina della regia viaggia dentro l'exe, i file della presentazione stanno nella sua cartella */
    internal sealed partial class Director : ApplicationContext
    {
        private const string HostApp = "director.app";
        private const string HostMedia = "director.media";
        private const string FileScaletta = "director.json";
        private const string UrlRegia = "https://" + HostApp + "/index.html";
        private const string UrlUscita = "https://" + HostApp + "/index.html?uscita";
        private const string UrlMonitor = "https://" + HostApp + "/index.html?monitor";

        private static readonly string Dati = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Program.Ricevitore ? "QPortalDirector\\Ricevitore" : "QPortalDirector");
        private static readonly string CartellaApp = Path.Combine(Dati, "app");
        private static readonly string CartellaBin = Path.Combine(Dati, "bin");
        private static readonly string CartellaWebView = Path.Combine(Dati, "WebView2");
        private static readonly string FileImpostazioni = Path.Combine(Dati, "impostazioni.json");

        private static readonly string[] EstVideo = { ".mp4", ".m4v", ".webm", ".mov" };
        private static readonly string[] EstImmagini = { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp" };
        private static readonly string[] EstAudio = { ".mp3", ".wav", ".m4a", ".aac", ".ogg", ".flac" };

        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly RegiaForm regia;
        private readonly UscitaForm uscita;
        private readonly Dictionary<CoreWebView2, string> scriptAvvio = new Dictionary<CoreWebView2, string>();

        private CoreWebView2Environment ambiente;
        private string progetto;
        private bool uscitaPronta;
        private bool chiusura;
        private bool avvisoSenzaProgetto;
        private bool primaApertura = true;

        /* ------------------------------------------------------------------ preparazione */

        public static bool Prepara()
        {
            try
            {
                Directory.CreateDirectory(CartellaApp);
                Directory.CreateDirectory(CartellaBin);
                Directory.CreateDirectory(CartellaWebView);
                Estrai("web.index.html", Path.Combine(CartellaApp, "index.html"), true);
                Estrai("bin.WebView2Loader.dll", Path.Combine(CartellaBin, "WebView2Loader.dll"), false);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Impossibile preparare i file del programma in " + Dati + ":\n\n" + ex.Message,
                    Program.Nome, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }

            try
            {
                CoreWebView2Environment.SetLoaderDllFolderPath(CartellaBin);
                string v = CoreWebView2Environment.GetAvailableBrowserVersionString();
                if (string.IsNullOrEmpty(v))
                {
                    throw new WebView2RuntimeNotFoundException();
                }
            }
            catch (WebView2RuntimeNotFoundException)
            {
                MessageBox.Show("Su questo computer manca Microsoft Edge WebView2 Runtime, necessario a " + Program.Nome + ".\n\n" +
                    "Su Windows 11 e' gia' presente; su Windows 10 va installato (Evergreen Runtime di Microsoft).",
                    Program.Nome, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            return true;
        }

        private static void Estrai(string risorsa, string destinazione, bool sempre)
        {
            using (Stream st = Assembly.GetExecutingAssembly().GetManifestResourceStream(risorsa))
            {
                if (st == null)
                {
                    throw new InvalidOperationException("risorsa mancante: " + risorsa);
                }
                if (!sempre && File.Exists(destinazione) && new FileInfo(destinazione).Length == st.Length)
                {
                    return;
                }
                using (var fs = new FileStream(destinazione, FileMode.Create, FileAccess.Write))
                {
                    st.CopyTo(fs);
                }
            }
        }

        /* ------------------------------------------------------------------ avvio */

        public Director()
        {
            if (Program.Ricevitore)
            {
                regia = new RegiaForm();
                uscita = new UscitaForm();
                AvviaRicevitore();
                return;
            }
            progetto = LeggiUltimoProgetto();
            AvviaTrasmettitore();

            regia = new RegiaForm();
            uscita = new UscitaForm();
            MainForm = regia;

            regia.FormClosing += RegiaInChiusura;
            uscita.FormClosing += UscitaInChiusura;
            regia.Shown += async (s, e) => await AvviaAsync();
            AggiornaTitolo();
            regia.Show();
        }

        private async Task AvviaAsync()
        {
            try
            {
                var opzioni = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
                ambiente = await CoreWebView2Environment.CreateAsync(null, CartellaWebView, opzioni);
                await regia.Web.EnsureCoreWebView2Async(ambiente);
                await Configura(regia.Web.CoreWebView2);

                /* la regia si adatta alla finestra: sotto 1600x900 (pixel logici) si rimpicciolisce tutta in proporzione */
                regia.Web.SizeChanged += (s, e) => AdattaRegia();
                regia.DpiChanged += (s, e) => regia.BeginInvoke(new Action(AdattaRegia));
                regia.Web.CoreWebView2.NavigationCompleted += (s, e) => AdattaRegia();
                AdattaRegia();

                regia.Web.CoreWebView2.Navigate(UrlRegia);

                /* con il maxischermo collegato l'uscita si apre da sola, a schermo intero */
                if (Screen.AllScreens.Length > 1)
                {
                    await ApriUscita();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(regia, "Avvio del motore grafico non riuscito:\n\n" + ex.Message, Program.Nome,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async Task Configura(CoreWebView2 core)
        {
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsPinchZoomEnabled = false;
            core.SetVirtualHostNameToFolderMapping(HostApp, CartellaApp, CoreWebView2HostResourceAccessKind.Allow);
            MappaProgetto(core);
            core.NewWindowRequested += (s, e) => e.Handled = true;
            /* webcam e schede di acquisizione (voce Ingresso): permesso dato solo alle pagine del programma */
            core.PermissionRequested += (s, e) =>
            {
                if ((e.PermissionKind == CoreWebView2PermissionKind.Camera || e.PermissionKind == CoreWebView2PermissionKind.Microphone) &&
                    e.Uri.StartsWith("https://" + HostApp + "/", StringComparison.OrdinalIgnoreCase))
                {
                    e.State = CoreWebView2PermissionState.Allow;
                }
            };
            core.WebMessageReceived += MessaggioRicevuto;
            await ImpostaAvvio(core);
        }

        private void MappaProgetto(CoreWebView2 core)
        {
            try
            {
                core.ClearVirtualHostNameToFolderMapping(HostMedia);
            }
            catch
            {
            }
            if (progetto != null)
            {
                core.SetVirtualHostNameToFolderMapping(HostMedia, progetto, CoreWebView2HostResourceAccessKind.Allow);
            }
        }

        /* dati di avvio letti dalla pagina prima di ogni suo script */
        private async Task ImpostaAvvio(CoreWebView2 core)
        {
            string vecchio;
            if (scriptAvvio.TryGetValue(core, out vecchio))
            {
                core.RemoveScriptToExecuteOnDocumentCreated(vecchio);
            }
            string id = await core.AddScriptToExecuteOnDocumentCreatedAsync("window.DIRECTOR_BOOT = " + DatiAvvio() + ";");
            scriptAvvio[core] = id;
        }

        private string DatiAvvio()
        {
            var d = new Dictionary<string, object>
            {
                ["ver"] = Program.Versione,
                ["project"] = progetto == null ? null : new Dictionary<string, object>
                {
                    ["name"] = Path.GetFileName(progetto.TrimEnd('\\')),
                    ["path"] = progetto
                },
                ["dataText"] = LeggiScaletta(),
                ["media"] = ElencaMedia(),
                ["hasCalendar"] = progetto != null && File.Exists(Path.Combine(progetto, "pagine", "mese_01.jpg")),
                ["remote"] = Program.Ricevitore
            };
            return json.Serialize(d);
        }

        /* misura di progetto della regia, in pixel logici (CSS): sotto questa misura tutta l'interfaccia
           si rimpicciolisce in proporzione, come lo zoom del browser, cosi' non si taglia nulla con
           il ridimensionamento di Windows al 125% o 150% su un Full HD */
        private const double RegiaLarga = 1600;
        private const double RegiaAlta = 900;

        private void AdattaRegia()
        {
            if (regia.Web == null || regia.WindowState == FormWindowState.Minimized)
            {
                return;
            }
            double dpi = regia.DeviceDpi / 96.0;
            double w = regia.Web.ClientSize.Width / dpi;
            double h = regia.Web.ClientSize.Height / dpi;
            if (w < 200 || h < 200)
            {
                return;
            }
            double z = Math.Round(Math.Min(1.0, Math.Min(w / RegiaLarga, h / RegiaAlta)), 3);
            if (Math.Abs(regia.Web.ZoomFactor - z) > 0.001)
            {
                regia.Web.ZoomFactor = z;
            }
        }

        /* ------------------------------------------------------------------ messaggi tra le finestre */

        private void MessaggioRicevuto(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            Dictionary<string, object> d;
            try
            {
                d = json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson);
            }
            catch
            {
                return;
            }
            if (d == null)
            {
                return;
            }

            object to;
            if (d.TryGetValue("to", out to))
            {
                object m;
                d.TryGetValue("m", out m);
                string testo = json.Serialize(m);
                if ((to as string) == "out")
                {
                    if (uscitaPronta && uscita.Visible && uscita.Web.CoreWebView2 != null)
                    {
                        uscita.Web.CoreWebView2.PostWebMessageAsJson(testo);
                    }
                }
                else if ((to as string) == "remote")
                {
                    /* riallineamento di una sola uscita remota appena collegata */
                    if (tx != null)
                    {
                        tx.InviaA(Testo(d, "id"), testo);
                    }
                }
                else if ((to as string) == "regia" && rx != null)
                {
                    rx.Su(testo);
                }
                else if ((to as string) == "regia" && regia.Web.CoreWebView2 != null)
                {
                    regia.Web.CoreWebView2.PostWebMessageAsJson(testo);
                }
                return;
            }

            object h;
            if (!d.TryGetValue("host", out h))
            {
                return;
            }
            switch (h as string)
            {
                case "regiaPronta":
                    StatoUscita();
                    if (progetto == null && primaApertura)
                    {
                        primaApertura = false;
                        regia.BeginInvoke(new Action(async () => await ApriProgetto()));
                    }
                    break;
                case "save":
                    SalvaScaletta(Testo(d, "text"));
                    break;
                case "openOut":
                    regia.BeginInvoke(new Action(async () => await ApriUscita()));
                    break;
                case "moveOut":
                    SpostaUscita();
                    break;
                case "closeOut":
                    NascondiUscita();
                    break;
                case "fullscreen":
                    AlternaSchermoIntero();
                    break;
                case "pick":
                    regia.BeginInvoke(new Action(async () => await ScegliFile(Testo(d, "kind"))));
                    break;
                case "pickAdd":
                    {
                        string tipo = Testo(d, "kind");
                        string req = Testo(d, "req");
                        regia.BeginInvoke(new Action(async () => await AggiungiDaSfoglia(tipo, req)));
                    }
                    break;
                case "dropFiles":
                    {
                        /* i percorsi dei file trascinati da Esplora risorse arrivano come oggetti aggiuntivi del messaggio */
                        var percorsi = new List<string>();
                        try
                        {
                            if (e.AdditionalObjects != null)
                            {
                                foreach (object o in e.AdditionalObjects)
                                {
                                    var f = o as CoreWebView2File;
                                    if (f != null && !string.IsNullOrEmpty(f.Path))
                                    {
                                        percorsi.Add(f.Path);
                                    }
                                }
                            }
                        }
                        catch
                        {
                        }
                        string req = Testo(d, "req");
                        regia.BeginInvoke(new Action(async () => await AggiungiPercorsi(percorsi, req)));
                    }
                    break;
                case "projSave":
                    {
                        string testo = Testo(d, "text");
                        string file = Testo(d, "file");
                        bool nuovo = Vero(d, "asNew");
                        regia.BeginInvoke(new Action(() => SalvaProgetto(testo, file, nuovo)));
                    }
                    break;
                case "diag":
                    regia.BeginInvoke(new Action(MandaDiagnosi));
                    break;
                case "updCheck":
                    ControllaAggiornamenti(Vero(d, "manual"));
                    break;
                case "updInstall":
                    InstallaAggiornamento();
                    break;
                case "updPage":
                    regia.BeginInvoke(new Action(ApriPaginaAggiornamento));
                    break;
                case "diagSave":
                    {
                        string rapporto = Testo(d, "text");
                        regia.BeginInvoke(new Action(() => SalvaDiagnosi(rapporto)));
                    }
                    break;
                case "pickHtml":
                    regia.BeginInvoke(new Action(ScegliHtml));
                    break;
                case "projOpen":
                    regia.BeginInvoke(new Action(async () => await ApriFileProgetto()));
                    break;
                case "openProject":
                    regia.BeginInvoke(new Action(async () => await ApriProgetto()));
                    break;
                case "remScan":
                case "remConnect":
                case "remDisconnect":
                case "remSync":
                case "remState":
                case "remQuality":
                case "remMute":
                    ComandoRemoto(h as string, d);
                    break;
                case "monReady":
                    MonitorPronto();
                    break;
                case "recStart":
                    regia.BeginInvoke(new Action(AvviaRegistrazione));
                    break;
                case "recStop":
                    regia.BeginInvoke(new Action(() => FermaRegistrazione(false)));
                    break;
                case "webRect":
                    /* area visibile dello schermo (taratura): la pagina web in onda occupa solo quella */
                    {
                        double x0 = Numero(d, "x0"), y0 = Numero(d, "y0"), x1 = Numero(d, "x1"), y1 = Numero(d, "y1");
                        regia.BeginInvoke(new Action(() =>
                        {
                            if (uscita != null && !uscita.IsDisposed)
                            {
                                uscita.RiquadroSito(x0, y0, x1, y1);
                            }
                        }));
                    }
                    break;
                case "webCue":
                case "webLoad":
                case "webShow":
                case "webSnap":
                case "webHide":
                case "webVeil":
                case "webMute":
                case "web":
                case "webLogin":
                case "webClear":
                    {
                        string cmd = h as string;
                        regia.BeginInvoke(new Action(async () => await ComandoWeb(cmd, d)));
                    }
                    break;
            }
        }

        private static string Testo(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v != null ? v.ToString() : "";
        }

        private void AllaRegia(object o)
        {
            if (regia.Web.CoreWebView2 != null)
            {
                regia.Web.CoreWebView2.PostWebMessageAsJson(json.Serialize(o));
            }
        }

        private void Avviso(string testo, bool errore)
        {
            AllaRegia(new Dictionary<string, object> { ["host"] = errore ? "err" : "info", ["m"] = testo });
        }

        /* ------------------------------------------------------------------ uscita */

        private async Task ApriUscita()
        {
            if (!uscita.Visible)
            {
                Screen secondo = Screen.AllScreens.FirstOrDefault(s => !s.Primary);
                if (secondo != null)
                {
                    uscita.APienoSchermo(secondo);
                }
                else
                {
                    uscita.InFinestra(Screen.PrimaryScreen);
                }
                uscita.Show();
            }

            if (uscita.Web.CoreWebView2 == null)
            {
                await uscita.Web.EnsureCoreWebView2Async(ambiente);
                await Configura(uscita.Web.CoreWebView2);
                await PreparaSito();
            }
            if (!uscitaPronta)
            {
                uscitaPronta = true;
                uscita.Web.CoreWebView2.Navigate(UrlUscita);
            }
            regia.Activate();
            StatoUscita();
        }

        private void SpostaUscita()
        {
            if (!uscita.Visible)
            {
                Avviso("Apri prima l'uscita", true);
                return;
            }
            Screen[] schermi = Screen.AllScreens;
            if (schermi.Length < 2)
            {
                AlternaSchermoIntero();
                return;
            }
            Screen ora = Screen.FromControl(uscita);
            int i = Array.FindIndex(schermi, s => s.DeviceName == ora.DeviceName);
            Screen dopo = schermi[(i + 1) % schermi.Length];
            uscita.APienoSchermo(dopo);
            regia.Activate();
            StatoUscita();
        }

        private void AlternaSchermoIntero()
        {
            if (!uscita.Visible)
            {
                return;
            }
            Screen s = Screen.FromControl(uscita);
            if (uscita.SchermoIntero)
            {
                uscita.InFinestra(s);
            }
            else
            {
                uscita.APienoSchermo(s);
            }
            StatoUscita();
        }

        private void StatoUscita()
        {
            string descr = "";
            if (uscita.Visible)
            {
                Screen s = Screen.FromControl(uscita);
                int n = Array.FindIndex(Screen.AllScreens, x => x.DeviceName == s.DeviceName) + 1;
                descr = (uscita.SchermoIntero ? "schermo " + n + " · " + s.Bounds.Width + "x" + s.Bounds.Height : "in finestra");
            }
            AllaRegia(new Dictionary<string, object>
            {
                ["host"] = "outstate",
                ["visible"] = uscita.Visible,
                ["screen"] = descr
            });
            AggiornaFlusso();
        }

        private void UscitaInChiusura(object sender, FormClosingEventArgs e)
        {
            if (chiusura)
            {
                return;
            }
            /* la X dell'uscita la nasconde soltanto */
            e.Cancel = true;
            NascondiUscita();
        }

        /* uscita spenta: finestra nascosta e pagina svuotata, cosi' nulla resta in riproduzione */
        private void NascondiUscita()
        {
            NascondiSito();
            uscita.Hide();
            if (uscita.Web.CoreWebView2 != null)
            {
                uscita.Web.CoreWebView2.Navigate("about:blank");
            }
            uscitaPronta = false;
            regia.Activate();
            StatoUscita();
        }

        private void RegiaInChiusura(object sender, FormClosingEventArgs e)
        {
            if (chiusura)
            {
                return;
            }
            DialogResult r = MessageBox.Show(regia, "Chiudere " + Program.Nome + "?\nAnche l'uscita sul maxischermo verra' chiusa.",
                Program.Nome, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            chiusura = true;
            FermaRegistrazione(true);
            FermaFlusso();
            if (tx != null)
            {
                tx.Ferma();
            }
            uscita.Close();
        }

        /* ------------------------------------------------------------------ presentazione (cartella) */

        private async Task ApriProgetto()
        {
            using (var dlg = new FolderBrowserDialog
            {
                Description = "Scegli la cartella della presentazione: video, immagini e musica stanno li', e li' viene salvata la scaletta (director.json).",
                ShowNewFolderButton = true
            })
            {
                if (progetto != null)
                {
                    dlg.SelectedPath = progetto;
                }
                if (dlg.ShowDialog(regia) != DialogResult.OK || string.IsNullOrEmpty(dlg.SelectedPath))
                {
                    return;
                }
                progetto = dlg.SelectedPath;
            }
            await UsaCartella();
        }

        /* la cartella in "progetto" diventa quella della presentazione: regia e uscita ripartono da li' */
        private async Task UsaCartella()
        {
            avvisoSenzaProgetto = false;
            SalvaUltimoProgetto(progetto);
            AggiornaTitolo();

            if (regia.Web.CoreWebView2 != null)
            {
                MappaProgetto(regia.Web.CoreWebView2);
                await ImpostaAvvio(regia.Web.CoreWebView2);
                regia.Web.CoreWebView2.Navigate(UrlRegia);
            }
            if (uscita.Web.CoreWebView2 != null)
            {
                MappaProgetto(uscita.Web.CoreWebView2);
                await ImpostaAvvio(uscita.Web.CoreWebView2);
                if (uscita.Visible)
                {
                    uscita.Web.CoreWebView2.Navigate(UrlUscita);
                }
            }
        }

        private void AggiornaTitolo()
        {
            regia.Text = Program.Nome + " " + Program.Versione + " - " +
                (progetto == null ? "nessuna presentazione" : Path.GetFileName(progetto.TrimEnd('\\')));
        }

        private string LeggiScaletta()
        {
            if (progetto == null)
            {
                return null;
            }
            string f = Path.Combine(progetto, FileScaletta);
            try
            {
                return File.Exists(f) ? File.ReadAllText(f, Encoding.UTF8) : null;
            }
            catch
            {
                return null;
            }
        }

        private void SalvaScaletta(string testo)
        {
            if (progetto == null)
            {
                if (!avvisoSenzaProgetto)
                {
                    avvisoSenzaProgetto = true;
                    Avviso("Nessuna presentazione aperta: la scaletta non viene salvata. Scegli la cartella dal pulsante in alto.", true);
                }
                return;
            }
            string dest = Path.Combine(progetto, FileScaletta);
            string tmp = dest + ".tmp";
            try
            {
                File.WriteAllText(tmp, testo, new UTF8Encoding(false));
                if (File.Exists(dest))
                {
                    File.Replace(tmp, dest, null);
                }
                else
                {
                    File.Move(tmp, dest);
                }
            }
            catch (Exception ex)
            {
                Avviso("Salvataggio della scaletta non riuscito: " + ex.Message, true);
            }
        }

        private List<Dictionary<string, string>> ElencaMedia()
        {
            var lista = new List<Dictionary<string, string>>();
            if (progetto == null || !Directory.Exists(progetto))
            {
                return lista;
            }
            Elenca(progetto, 0, lista);
            return lista.OrderBy(x => x["tipo"]).ThenBy(x => x["file"], StringComparer.OrdinalIgnoreCase).ToList();
        }

        private void Elenca(string cartella, int livello, List<Dictionary<string, string>> lista)
        {
            if (lista.Count > 2000)
            {
                return;
            }
            try
            {
                foreach (string f in Directory.GetFiles(cartella))
                {
                    string tipo = TipoFile(f);
                    if (tipo == null)
                    {
                        continue;
                    }
                    if ((File.GetAttributes(f) & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        continue;
                    }
                    lista.Add(new Dictionary<string, string> { ["file"] = Relativo(f), ["tipo"] = tipo });
                }
                if (livello >= 2)
                {
                    return;
                }
                foreach (string c in Directory.GetDirectories(cartella))
                {
                    string nome = Path.GetFileName(c);
                    if (nome.Equals("pagine", StringComparison.OrdinalIgnoreCase) || nome.Equals(CartellaRec, StringComparison.OrdinalIgnoreCase) || nome.StartsWith("."))
                    {
                        continue;
                    }
                    if ((new DirectoryInfo(c).Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        continue;
                    }
                    Elenca(c, livello + 1, lista);
                }
            }
            catch
            {
            }
        }

        private static string TipoFile(string f)
        {
            string e = Path.GetExtension(f).ToLowerInvariant();
            if (EstVideo.Contains(e))
            {
                return "video";
            }
            if (EstImmagini.Contains(e))
            {
                return "immagine";
            }
            if (EstAudio.Contains(e))
            {
                return "audio";
            }
            return null;
        }

        private string Relativo(string percorso)
        {
            string base_ = progetto.TrimEnd('\\') + "\\";
            if (!percorso.StartsWith(base_, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return percorso.Substring(base_.Length).Replace('\\', '/');
        }

        /* ------------------------------------------------------------------ scelta file, esporta, importa */

        private async Task ScegliFile(string tipo)
        {
            if (progetto == null)
            {
                Avviso("Apri prima la cartella della presentazione", true);
                return;
            }
            string filtro;
            switch (tipo)
            {
                case "video":
                    filtro = "Video (*.mp4;*.m4v;*.webm;*.mov)|*.mp4;*.m4v;*.webm;*.mov";
                    break;
                case "immagine":
                    filtro = "Immagini (*.jpg;*.jpeg;*.png;*.gif;*.webp;*.bmp)|*.jpg;*.jpeg;*.png;*.gif;*.webp;*.bmp";
                    break;
                default:
                    filtro = "Audio e video (*.mp3;*.wav;*.m4a;*.aac;*.ogg;*.flac;*.mp4;*.m4v;*.webm)|*.mp3;*.wav;*.m4a;*.aac;*.ogg;*.flac;*.mp4;*.m4v;*.webm";
                    break;
            }
            string scelto;
            using (var dlg = new OpenFileDialog { Filter = filtro, InitialDirectory = progetto, Title = "Scegli il file" })
            {
                if (dlg.ShowDialog(regia) != DialogResult.OK)
                {
                    return;
                }
                scelto = dlg.FileName;
            }

            string rel = await PortaInProgetto(scelto);
            if (rel == null)
            {
                return;
            }

            AllaRegia(new Dictionary<string, object> { ["host"] = "media", ["list"] = ElencaMedia() });
            AllaRegia(new Dictionary<string, object> { ["host"] = "picked", ["file"] = rel });
        }

        /* percorso relativo alla cartella della presentazione; un file che sta fuori viene prima copiato dentro,
           cosi' la presentazione resta completa e spostabile. null = copia non riuscita */
        private async Task<string> PortaInProgetto(string scelto)
        {
            string rel = Relativo(scelto);
            if (rel != null)
            {
                return rel;
            }
            string dest = Path.Combine(progetto, Path.GetFileName(scelto));
            if (File.Exists(dest) && new FileInfo(dest).Length != new FileInfo(scelto).Length)
            {
                string nome = Path.GetFileNameWithoutExtension(scelto);
                string est = Path.GetExtension(scelto);
                int n = 2;
                do
                {
                    dest = Path.Combine(progetto, nome + " (" + n + ")" + est);
                    n++;
                } while (File.Exists(dest));
            }
            if (!File.Exists(dest))
            {
                Avviso("Copia di " + Path.GetFileName(scelto) + " nella cartella della presentazione in corso...", false);
                try
                {
                    string da = scelto;
                    string a = dest;
                    await Task.Run(() => File.Copy(da, a));
                }
                catch (Exception ex)
                {
                    Avviso("Copia non riuscita di " + Path.GetFileName(scelto) + ": " + ex.Message, true);
                    return null;
                }
                Avviso("Copiato nella cartella della presentazione: " + Path.GetFileName(dest), false);
            }
            return Relativo(dest);
        }

        /* "Aggiungi video / immagine": sfoglia classico, anche piu' file insieme */
        private async Task AggiungiDaSfoglia(string tipo, string req)
        {
            if (progetto == null)
            {
                Avviso("Apri prima la cartella della presentazione", true);
                return;
            }
            string filtro = tipo == "immagine"
                ? "Immagini (*.jpg;*.jpeg;*.png;*.gif;*.webp;*.bmp)|*.jpg;*.jpeg;*.png;*.gif;*.webp;*.bmp"
                : "Video (*.mp4;*.m4v;*.webm;*.mov)|*.mp4;*.m4v;*.webm;*.mov";
            string[] scelti;
            using (var dlg = new OpenFileDialog
            {
                Filter = filtro,
                InitialDirectory = progetto,
                Multiselect = true,
                Title = tipo == "immagine" ? "Aggiungi immagini alla scaletta" : "Aggiungi video alla scaletta"
            })
            {
                if (dlg.ShowDialog(regia) != DialogResult.OK)
                {
                    return;
                }
                scelti = dlg.FileNames;
            }
            await AggiungiPercorsi(scelti.ToList(), req);
        }

        /* file (o cartelle) da aggiungere alla scaletta: copiati nel progetto se serve, poi passati alla regia */
        private async Task AggiungiPercorsi(List<string> percorsi, string req)
        {
            if (progetto == null)
            {
                Avviso("Apri prima la cartella della presentazione", true);
                return;
            }
            var file = new List<string>();
            foreach (string p in percorsi)
            {
                if (Directory.Exists(p))
                {
                    try
                    {
                        file.AddRange(Directory.GetFiles(p)
                            .Where(f => TipoFile(f) == "video" || TipoFile(f) == "immagine")
                            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
                    }
                    catch
                    {
                    }
                }
                else if (File.Exists(p))
                {
                    file.Add(p);
                }
            }

            var aggiunti = new List<object>();
            var scartati = new List<string>();
            int copiati = 0;
            foreach (string f in file)
            {
                string tipo = TipoFile(f);
                if (tipo != "video" && tipo != "immagine")
                {
                    scartati.Add(Path.GetFileName(f));
                    continue;
                }
                bool fuori = Relativo(f) == null;
                string rel = await PortaInProgetto(f);
                if (rel == null)
                {
                    continue;
                }
                if (fuori)
                {
                    copiati++;
                }
                aggiunti.Add(new Dictionary<string, object> { ["file"] = rel, ["tipo"] = tipo });
            }

            AllaRegia(new Dictionary<string, object> { ["host"] = "media", ["list"] = ElencaMedia() });
            AllaRegia(new Dictionary<string, object>
            {
                ["host"] = "added",
                ["req"] = req,
                ["files"] = aggiunti,
                ["skipped"] = scartati,
                ["copied"] = copiati
            });
        }

        /* ------------------------------------------------------------------ progetto (file .qpd) */

        private const string FiltroProgetto = "Progetto Q-Portal Director (*.qpd)|*.qpd";

        /* nome del file di progetto come lo ricorda la regia: solo il nome se sta nella cartella della presentazione */
        private string NomeProgetto(string percorso)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(percorso)) ?? "";
            return progetto != null && string.Equals(dir.TrimEnd('\\'), Path.GetFullPath(progetto).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(percorso)
                : Path.GetFullPath(percorso);
        }

        private void SalvaProgetto(string testo, string file, bool conNome)
        {
            if (progetto == null)
            {
                Avviso("Apri prima la cartella della presentazione: il progetto si salva li', insieme a video e immagini.", true);
                return;
            }
            string dest = null;
            if (!conNome && !string.IsNullOrEmpty(file))
            {
                dest = Path.IsPathRooted(file) ? file : Path.Combine(progetto, file);
            }
            if (dest == null)
            {
                string base0 = string.IsNullOrEmpty(file) ? Path.GetFileName(progetto.TrimEnd('\\')) : Path.GetFileNameWithoutExtension(file);
                using (var dlg = new SaveFileDialog
                {
                    Filter = FiltroProgetto,
                    DefaultExt = "qpd",
                    AddExtension = true,
                    FileName = base0 + ".qpd",
                    InitialDirectory = progetto,
                    Title = "Salva il progetto"
                })
                {
                    if (dlg.ShowDialog(regia) != DialogResult.OK)
                    {
                        return;
                    }
                    dest = dlg.FileName;
                }
            }
            string tmp = dest + ".tmp";
            try
            {
                File.WriteAllText(tmp, testo, new UTF8Encoding(false));
                if (File.Exists(dest))
                {
                    File.Replace(tmp, dest, null);
                }
                else
                {
                    File.Move(tmp, dest);
                }
            }
            catch (Exception ex)
            {
                Avviso("Salvataggio del progetto non riuscito: " + ex.Message, true);
                return;
            }
            string nome = NomeProgetto(dest);
            AllaRegia(new Dictionary<string, object>
            {
                ["host"] = "projSaved",
                ["file"] = nome,
                ["fuori"] = Path.IsPathRooted(nome)
            });
        }

        /* file HTML locale per una voce Pagina web: nella cartella della presentazione basta il nome */
        private void ScegliHtml()
        {
            using (var dlg = new OpenFileDialog
            {
                Filter = "Pagina HTML (*.html;*.htm)|*.html;*.htm",
                InitialDirectory = progetto ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Title = "Scegli il file HTML da mandare in onda"
            })
            {
                if (dlg.ShowDialog(regia) != DialogResult.OK)
                {
                    return;
                }
                AllaRegia(new Dictionary<string, object>
                {
                    ["host"] = "htmlPicked",
                    ["path"] = NomeProgetto(dlg.FileName)
                });
            }
        }

        private async Task ApriFileProgetto()
        {
            string scelto;
            using (var dlg = new OpenFileDialog
            {
                Filter = FiltroProgetto + "|Scaletta esportata (*.json)|*.json",
                InitialDirectory = progetto ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Title = "Apri un progetto"
            })
            {
                if (dlg.ShowDialog(regia) != DialogResult.OK)
                {
                    return;
                }
                scelto = dlg.FileName;
            }
            string testo;
            Dictionary<string, object> d;
            try
            {
                testo = File.ReadAllText(scelto, Encoding.UTF8);
                d = json.Deserialize<Dictionary<string, object>>(testo);
            }
            catch (Exception ex)
            {
                Avviso("Lettura non riuscita: " + ex.Message, true);
                return;
            }
            if (d == null || !(d.ContainsKey("lista")))
            {
                Avviso("Il file non e' un progetto di Q-Portal Director.", true);
                return;
            }
            bool qpd = string.Equals(Path.GetExtension(scelto), ".qpd", StringComparison.OrdinalIgnoreCase);
            string dir = Path.GetDirectoryName(Path.GetFullPath(scelto));
            bool stessa = progetto != null && string.Equals(dir.TrimEnd('\\'), Path.GetFullPath(progetto).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

            /* stessa cartella (o vecchia scaletta .json): si carica nella presentazione aperta, l'uscita resta com'e' */
            if (stessa || !qpd)
            {
                if (progetto == null)
                {
                    Avviso("Apri prima la cartella della presentazione.", true);
                    return;
                }
                AllaRegia(new Dictionary<string, object>
                {
                    ["host"] = "projOpened",
                    ["text"] = testo,
                    ["file"] = qpd ? Path.GetFileName(scelto) : ""
                });
                return;
            }

            /* progetto di un'altra cartella: quella diventa la cartella della presentazione */
            d["prog"] = new Dictionary<string, object> { ["file"] = Path.GetFileName(scelto), ["aperto"] = true };
            progetto = dir;
            try
            {
                File.WriteAllText(Path.Combine(progetto, FileScaletta), json.Serialize(d), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Avviso("Apertura non riuscita: " + ex.Message, true);
                return;
            }
            await UsaCartella();
        }

        /* ------------------------------------------------------------------ impostazioni */

        private Dictionary<string, object> LeggiImp()
        {
            try
            {
                if (File.Exists(FileImpostazioni))
                {
                    var d = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(FileImpostazioni, Encoding.UTF8));
                    if (d != null)
                    {
                        return d;
                    }
                }
            }
            catch
            {
            }
            return new Dictionary<string, object>();
        }

        private void ScriviImp(string chiave, object valore)
        {
            try
            {
                Dictionary<string, object> d = LeggiImp();
                d[chiave] = valore;
                Directory.CreateDirectory(Dati);
                File.WriteAllText(FileImpostazioni, json.Serialize(d), new UTF8Encoding(false));
            }
            catch
            {
            }
        }

        private string LeggiUltimoProgetto()
        {
            object p;
            if (LeggiImp().TryGetValue("ultimoProgetto", out p) && p is string s && Directory.Exists(s))
            {
                return s;
            }
            return null;
        }

        private void SalvaUltimoProgetto(string p)
        {
            ScriviImp("ultimoProgetto", p);
        }
    }
}
