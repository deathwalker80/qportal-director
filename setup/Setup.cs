using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace QPortalSetup
{
    /* Installazione di Q-Portal Director, senza diritti di amministratore: tutto nel profilo dell'utente.
       Lo stesso sorgente fa da installazione (se nell'exe c'e' il carico) e da disinstallazione (se non c'e').

       Righe di comando:
         QPortalDirector_Setup.exe /S [/D=cartella] [/NODESKTOP] [/NOFFMPEG] [/PULITO]   installazione silenziosa
                                   (/PULITO = cancella anche i dati di questo utente lasciati da versioni precedenti)
         QPortalDirector_Setup.exe /AGGIORNA                                   avviato dal programma: aggiorna dov'e' gia' installato
         Disinstalla.exe /S                                                    disinstallazione silenziosa */
    internal static class Programma
    {
        public const string Nome = "Q-Portal Director";
        public const string NomeReceiver = "Q-Portal Receiver";
        public const string Versione = "0.8.1 Beta";
        public const string Chiave = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\QPortalDirector";
        public const string ExeDirector = "QPortalDirector.exe";
        public const string ExeReceiver = "QPortalReceiver.exe";
        public const string ExeFfmpeg = "ffmpeg.exe";
        public const string ExeDisinstalla = "Disinstalla.exe";

        public static readonly Color Fondo = Color.FromArgb(23, 24, 28);
        public static readonly Color Fondo2 = Color.FromArgb(33, 34, 40);
        public static readonly Color Testo = Color.FromArgb(239, 230, 224);
        public static readonly Color Tenue = Color.FromArgb(154, 141, 146);
        public static readonly Color Oro = Color.FromArgb(217, 180, 90);

        public static string CartellaPredefinita
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", Nome); }
        }

        public static string MenuStart
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Nome); }
        }

        public static string Desktop
        {
            get { return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory); }
        }

        public static Stream Carico()
        {
            return Assembly.GetExecutingAssembly().GetManifestResourceStream("carico.zip");
        }

        private static bool Ha(string[] a, string voce)
        {
            return a.Any(x => string.Equals(x, voce, StringComparison.OrdinalIgnoreCase));
        }

        [STAThread]
        private static int Main(string[] a)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool silenzioso = Ha(a, "/S");
            bool installa;
            using (Stream c = Carico())
            {
                installa = c != null;
            }

            if (installa)
            {
                /* se e' gia' installato si propone (e in aggiornamento si usa) la stessa cartella */
                string gia = Lavori.CartellaInstallata();
                string dir = gia.Length > 0 && Directory.Exists(gia) ? gia : CartellaPredefinita;
                foreach (string x in a)
                {
                    if (x.StartsWith("/D=", StringComparison.OrdinalIgnoreCase) && x.Length > 3)
                    {
                        dir = x.Substring(3).Trim('"');
                    }
                }
                if (silenzioso)
                {
                    try
                    {
                        if (Ha(a, "/PULITO"))
                        {
                            Lavori.CancellaDati();
                        }
                        Lavori.Installa(dir, !Ha(a, "/NODESKTOP"), !Ha(a, "/NOFFMPEG"), null);
                        return 0;
                    }
                    catch
                    {
                        return 1;
                    }
                }
                Application.Run(new Finestra(true, dir, Ha(a, "/AGGIORNA")));
                return 0;
            }

            /* disinstallazione: prima ci si copia fuori dalla cartella da cancellare, poi si lavora dalla copia */
            string cartella = Lavori.CartellaInstallata();
            string qui = Path.GetDirectoryName(Application.ExecutablePath);
            int i = Array.FindIndex(a, x => string.Equals(x, "/DA", StringComparison.OrdinalIgnoreCase));
            if (i >= 0 && i + 1 < a.Length)
            {
                cartella = a[i + 1];
            }
            else if (File.Exists(Path.Combine(qui, ExeDirector)))
            {
                cartella = qui;
                try
                {
                    string copia = Path.Combine(Path.GetTempPath(), "QPortalDirector_Disinstalla_" + Process.GetCurrentProcess().Id + ".exe");
                    File.Copy(Application.ExecutablePath, copia, true);
                    Process.Start(new ProcessStartInfo(copia, (silenzioso ? "/S " : "") + "/DA \"" + cartella + "\"") { UseShellExecute = false });
                    return 0;
                }
                catch
                {
                    /* la copia non si riesce a fare: si prosegue da qui, restera' solo questo file */
                }
            }
            if (string.IsNullOrEmpty(cartella))
            {
                if (!silenzioso)
                {
                    MessageBox.Show(Nome + " non risulta installato per questo utente.", Nome, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return 1;
            }
            if (silenzioso)
            {
                try
                {
                    Lavori.Disinstalla(cartella, false);
                    Lavori.CancellaSeStesso();
                    return 0;
                }
                catch
                {
                    return 1;
                }
            }
            Application.Run(new Finestra(false, cartella, false));
            return 0;
        }
    }

    internal static class Lavori
    {
        /* il carico di questa installazione contiene ffmpeg? (installazione completa) oppure no (installazione leggera) */
        public static bool CaricoConFfmpeg()
        {
            try
            {
                using (Stream s = Programma.Carico())
                using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
                {
                    return zip.Entries.Any(e => string.Equals(e.Name, Programma.ExeFfmpeg, StringComparison.OrdinalIgnoreCase));
                }
            }
            catch
            {
                return false;
            }
        }

        public static string CartellaInstallata()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Programma.Chiave))
                {
                    object v = k == null ? null : k.GetValue("InstallLocation");
                    return v == null ? "" : v.ToString();
                }
            }
            catch
            {
                return "";
            }
        }

        /* dati del programma per questo utente: ultima presentazione aperta, preferenze, tarature, accessi delle pagine web.
           Le cartelle delle presentazioni (con il loro director.json) non stanno qui e non si toccano. */
        public static string CartellaDati
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QPortalDirector"); }
        }

        public static bool CiSonoDati()
        {
            try
            {
                return Directory.Exists(CartellaDati) && Directory.EnumerateFileSystemEntries(CartellaDati).Any();
            }
            catch
            {
                return false;
            }
        }

        public static void CancellaDati()
        {
            try
            {
                if (Directory.Exists(CartellaDati))
                {
                    Directory.Delete(CartellaDati, true);
                }
            }
            catch
            {
            }
        }

        /* i due programmi in esecuzione da quella cartella */
        public static List<Process> InEsecuzione(string cartella)
        {
            var esito = new List<Process>();
            foreach (string nome in new[] { "QPortalDirector", "QPortalReceiver" })
            {
                foreach (Process p in Process.GetProcessesByName(nome))
                {
                    try
                    {
                        if (string.Equals(Path.GetDirectoryName(p.MainModule.FileName).TrimEnd('\\'), cartella.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        {
                            esito.Add(p);
                        }
                    }
                    catch
                    {
                    }
                }
            }
            return esito;
        }

        private static void Collegamento(string file, string destinazione, string descrizione)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(t);
            try
            {
                object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { file });
                Type tl = lnk.GetType();
                tl.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { destinazione });
                tl.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { Path.GetDirectoryName(destinazione) });
                tl.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { descrizione });
                tl.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { destinazione + ",0" });
                tl.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
            }
        }

        /* avanza(frazione 0-1, testo) puo' essere null (installazione silenziosa) */
        public static void Installa(string cartella, bool desktop, bool ffmpeg, Action<double, string> avanza)
        {
            Directory.CreateDirectory(cartella);
            long scritti = 0;
            using (Stream s = Programma.Carico())
            using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
            {
                var voci = zip.Entries.Where(e => e.Length > 0 && (ffmpeg || !string.Equals(e.Name, Programma.ExeFfmpeg, StringComparison.OrdinalIgnoreCase))).ToList();
                long totale = Math.Max(1, voci.Sum(e => e.Length));
                byte[] pezzo = new byte[1 << 20];
                foreach (ZipArchiveEntry e in voci)
                {
                    /* solo file nella radice del carico: nessun percorso che esca dalla cartella */
                    string file = Path.Combine(cartella, Path.GetFileName(e.FullName));
                    string tmp = file + ".nuovo";
                    using (Stream da = e.Open())
                    using (var a = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                    {
                        int n;
                        while ((n = da.Read(pezzo, 0, pezzo.Length)) > 0)
                        {
                            a.Write(pezzo, 0, n);
                            scritti += n;
                            if (avanza != null)
                            {
                                avanza((double)scritti / totale, "Copio " + e.Name + "…");
                            }
                        }
                    }
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                    File.Move(tmp, file);
                }
            }

            if (avanza != null)
            {
                avanza(1, "Creo i collegamenti…");
            }
            string director = Path.Combine(cartella, Programma.ExeDirector);
            string receiver = Path.Combine(cartella, Programma.ExeReceiver);
            Directory.CreateDirectory(Programma.MenuStart);
            Collegamento(Path.Combine(Programma.MenuStart, Programma.Nome + ".lnk"), director, "Regia per presentazioni su maxischermo");
            Collegamento(Path.Combine(Programma.MenuStart, Programma.NomeReceiver + ".lnk"), receiver, "Monitor di rete di Q-Portal Director");
            Collegamento(Path.Combine(Programma.MenuStart, "Leggimi.lnk"), Path.Combine(cartella, "LEGGIMI.txt"), "Istruzioni e novita'");
            Collegamento(Path.Combine(Programma.MenuStart, "Disinstalla " + Programma.Nome + ".lnk"), Path.Combine(cartella, Programma.ExeDisinstalla), "Rimuove Q-Portal Director da questo utente");
            if (desktop)
            {
                Collegamento(Path.Combine(Programma.Desktop, Programma.Nome + ".lnk"), director, "Regia per presentazioni su maxischermo");
                Collegamento(Path.Combine(Programma.Desktop, Programma.NomeReceiver + ".lnk"), receiver, "Monitor di rete di Q-Portal Director");
            }

            long peso = 0;
            foreach (string f in Directory.GetFiles(cartella))
            {
                peso += new FileInfo(f).Length;
            }
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Programma.Chiave))
            {
                k.SetValue("DisplayName", Programma.Nome);
                k.SetValue("DisplayVersion", Programma.Versione);
                k.SetValue("Publisher", "Polizia di Stato - Questura della Spezia");
                k.SetValue("InstallLocation", cartella);
                k.SetValue("DisplayIcon", director + ",0");
                k.SetValue("UninstallString", "\"" + Path.Combine(cartella, Programma.ExeDisinstalla) + "\"");
                k.SetValue("QuietUninstallString", "\"" + Path.Combine(cartella, Programma.ExeDisinstalla) + "\" /S");
                k.SetValue("EstimatedSize", (int)(peso / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        private static void Via(string file)
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch
            {
            }
        }

        /* toglie solo cio' che l'installazione ha messo: i file noti, i collegamenti, la voce di "App installate".
           Presentazioni, progetti e registrazioni stanno nelle cartelle dell'utente e non si toccano. */
        public static void Disinstalla(string cartella, bool ancheImpostazioni)
        {
            foreach (string f in new[] { Programma.ExeDirector, Programma.ExeReceiver, Programma.ExeFfmpeg, Programma.ExeDisinstalla, "LEGGIMI.txt", "FFMPEG_LICENZA.txt" })
            {
                Via(Path.Combine(cartella, f));
                Via(Path.Combine(cartella, f + ".nuovo"));
            }
            try
            {
                /* la cartella si toglie solo se e' rimasta vuota */
                if (Directory.Exists(cartella) && !Directory.EnumerateFileSystemEntries(cartella).Any())
                {
                    Directory.Delete(cartella);
                }
            }
            catch
            {
            }
            foreach (string l in new[] { Programma.Nome + ".lnk", Programma.NomeReceiver + ".lnk", "Leggimi.lnk", "Disinstalla " + Programma.Nome + ".lnk" })
            {
                Via(Path.Combine(Programma.MenuStart, l));
            }
            try
            {
                if (Directory.Exists(Programma.MenuStart) && !Directory.EnumerateFileSystemEntries(Programma.MenuStart).Any())
                {
                    Directory.Delete(Programma.MenuStart);
                }
            }
            catch
            {
            }
            Via(Path.Combine(Programma.Desktop, Programma.Nome + ".lnk"));
            Via(Path.Combine(Programma.Desktop, Programma.NomeReceiver + ".lnk"));
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(Programma.Chiave, false);
            }
            catch
            {
            }
            if (ancheImpostazioni)
            {
                CancellaDati();
            }
        }

        /* la copia temporanea della disinstallazione si cancella da sola qualche secondo dopo la chiusura */
        public static void CancellaSeStesso()
        {
            try
            {
                string io = Application.ExecutablePath;
                if (!io.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 4 >nul & del /f /q \"" + io + "\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            catch
            {
            }
        }
    }

    internal sealed class Finestra : Form
    {
        private readonly bool installa;
        private string cartella;
        private readonly TextBox campo;
        private readonly CheckBox cDesktop;
        private readonly CheckBox cFfmpeg;
        private readonly CheckBox cDati;
        private readonly CheckBox cAvvia;
        private readonly CheckBox cZero;
        private readonly Label stato;
        private readonly Panel barra;
        private readonly Panel barraPiena;
        private readonly Button vai;
        private readonly Button chiudi;
        private bool fatto;
        private readonly bool aggiorna;

        private static Button Pulsante(string testo, bool principale)
        {
            var b = new Button
            {
                Text = testo,
                FlatStyle = FlatStyle.Flat,
                BackColor = principale ? Programma.Oro : Programma.Fondo2,
                ForeColor = principale ? Color.FromArgb(20, 16, 8) : Programma.Testo,
                Font = new Font("Segoe UI", 9.5f, principale ? FontStyle.Bold : FontStyle.Regular),
                Cursor = Cursors.Hand,
                UseVisualStyleBackColor = false
            };
            b.FlatAppearance.BorderColor = principale ? Programma.Oro : Color.FromArgb(70, 66, 72);
            b.FlatAppearance.BorderSize = 1;
            return b;
        }

        private static CheckBox Spunta(string testo, bool attiva, int y)
        {
            return new CheckBox
            {
                Text = testo,
                Checked = attiva,
                ForeColor = Programma.Testo,
                BackColor = Programma.Fondo,
                Font = new Font("Segoe UI", 9.5f),
                FlatStyle = FlatStyle.Flat,
                Location = new Point(28, y),
                Size = new Size(504, 24)
            };
        }

        public Finestra(bool installa, string cartella, bool aggiorna)
        {
            this.installa = installa;
            this.cartella = cartella;
            this.aggiorna = aggiorna;
            Text = Programma.Nome + " " + Programma.Versione + (installa ? " - Installazione" : " - Disinstallazione");
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(560, installa ? 400 : 290);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Programma.Fondo;
            ForeColor = Programma.Testo;
            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch
            {
            }

            Controls.Add(new Label
            {
                Text = Programma.Nome.ToUpperInvariant(),
                ForeColor = Programma.Oro,
                Font = new Font("Segoe UI", 17f, FontStyle.Bold),
                Location = new Point(24, 20),
                Size = new Size(512, 36)
            });
            Controls.Add(new Label
            {
                Text = installa
                    ? "Versione " + Programma.Versione + " · con " + Programma.NomeReceiver + " · non servono diritti di amministratore"
                    : "Rimuove il programma da questo utente. Presentazioni, progetti e registrazioni non vengono toccati.",
                ForeColor = Programma.Tenue,
                Font = new Font("Segoe UI", 9f),
                Location = new Point(27, 58),
                Size = new Size(510, 36)
            });

            int y = 104;
            if (installa)
            {
                Controls.Add(new Label
                {
                    Text = "CARTELLA DI INSTALLAZIONE",
                    ForeColor = Programma.Tenue,
                    Font = new Font("Segoe UI", 7.5f, FontStyle.Bold),
                    Location = new Point(28, y),
                    Size = new Size(400, 16)
                });
                campo = new TextBox
                {
                    Text = cartella,
                    BackColor = Programma.Fondo2,
                    ForeColor = Programma.Testo,
                    BorderStyle = BorderStyle.FixedSingle,
                    Font = new Font("Segoe UI", 9.5f),
                    Location = new Point(28, y + 20),
                    Size = new Size(400, 25)
                };
                Controls.Add(campo);
                Button sfoglia = Pulsante("Sfoglia…", false);
                sfoglia.Location = new Point(436, y + 19);
                sfoglia.Size = new Size(96, 27);
                sfoglia.Click += (s, e) =>
                {
                    using (var d = new FolderBrowserDialog { Description = "Cartella in cui installare " + Programma.Nome, ShowNewFolderButton = true })
                    {
                        if (d.ShowDialog(this) == DialogResult.OK)
                        {
                            campo.Text = Path.Combine(d.SelectedPath, Programma.Nome);
                        }
                    }
                };
                Controls.Add(sfoglia);
                y += 62;
                cDesktop = Spunta("Collegamenti sul desktop (Director e Receiver)", true, y);
                bool conFfmpeg = Lavori.CaricoConFfmpeg();
                cFfmpeg = Spunta(conFfmpeg
                    ? "Registrazione e monitor di rete (ffmpeg, 165 MB)"
                    : "Registrazione e monitor di rete: non compresi (copia ffmpeg.exe nella cartella)", conFfmpeg, y + 28);
                cFfmpeg.Enabled = conFfmpeg;
                cAvvia = Spunta("Avvia " + Programma.Nome + " alla fine", true, y + 56);
                /* dati lasciati da una versione usata prima su questo computer (ultima presentazione, preferenze, tarature):
                   in una prima installazione si parte da zero, se non si toglie la spunta */
                cZero = Spunta("Parti da zero: cancella ultima presentazione e preferenze di versioni precedenti", Lavori.CartellaInstallata().Length == 0 && Lavori.CiSonoDati(), y + 84);
                cZero.Enabled = Lavori.CiSonoDati();
                Controls.Add(cDesktop);
                Controls.Add(cFfmpeg);
                Controls.Add(cAvvia);
                Controls.Add(cZero);
                y += 124;
            }
            else
            {
                Controls.Add(new Label
                {
                    Text = "Installato in: " + cartella,
                    ForeColor = Programma.Testo,
                    Font = new Font("Segoe UI", 9f),
                    Location = new Point(28, y),
                    Size = new Size(504, 36)
                });
                cDati = Spunta("Cancella anche impostazioni e dati interni del programma", false, y + 40);
                Controls.Add(cDati);
                y += 78;
            }

            barra = new Panel { BackColor = Programma.Fondo2, Location = new Point(28, y), Size = new Size(504, 8) };
            barraPiena = new Panel { BackColor = Programma.Oro, Location = new Point(0, 0), Size = new Size(0, 8) };
            barra.Controls.Add(barraPiena);
            Controls.Add(barra);
            stato = new Label
            {
                Text = "",
                ForeColor = Programma.Tenue,
                Font = new Font("Segoe UI", 9f),
                Location = new Point(28, y + 14),
                Size = new Size(504, 36)
            };
            Controls.Add(stato);

            vai = Pulsante(installa ? "Installa" : "Disinstalla", true);
            vai.Location = new Point(300, ClientSize.Height - 52);
            vai.Size = new Size(120, 32);
            vai.Click += (s, e) => Avvia();
            Controls.Add(vai);
            chiudi = Pulsante("Annulla", false);
            chiudi.Location = new Point(428, ClientSize.Height - 52);
            chiudi.Size = new Size(104, 32);
            chiudi.Click += (s, e) => Close();
            Controls.Add(chiudi);
            AcceptButton = vai;
            CancelButton = chiudi;

            if (installa && aggiorna)
            {
                /* aggiornamento chiesto dal programma: stesse scelte dell'installazione che c'e' gia', e parte da solo */
                cDesktop.Checked = File.Exists(Path.Combine(Programma.Desktop, Programma.Nome + ".lnk"));
                cFfmpeg.Checked = cFfmpeg.Enabled && File.Exists(Path.Combine(cartella, Programma.ExeFfmpeg));
                cZero.Checked = false;
                Shown += (s, e) => AttendiEAvvia();
            }
        }

        /* il programma che ha chiesto l'aggiornamento si sta chiudendo: si aspetta fino a 20 secondi che finisca */
        private void AttendiEAvvia()
        {
            vai.Enabled = false;
            stato.Text = "Aspetto la chiusura di " + Programma.Nome + "\u2026";
            var filo = new Thread(() =>
            {
                for (int i = 0; i < 40 && Lavori.InEsecuzione(cartella).Count > 0; i++)
                {
                    Thread.Sleep(500);
                }
                BeginInvoke(new Action(() =>
                {
                    vai.Enabled = true;
                    Avvia();
                }));
            });
            filo.IsBackground = true;
            filo.Start();
        }

        private void Avanza(double frazione, string testo)
        {
            if (IsDisposed)
            {
                return;
            }
            BeginInvoke(new Action(() =>
            {
                barraPiena.Width = (int)Math.Round(barra.Width * Math.Max(0, Math.Min(1, frazione)));
                stato.Text = testo;
            }));
        }

        private void Avvia()
        {
            if (fatto)
            {
                Close();
                return;
            }
            if (installa)
            {
                cartella = campo.Text.Trim().Trim('"');
                if (cartella.Length < 4 || !Path.IsPathRooted(cartella))
                {
                    stato.ForeColor = Color.FromArgb(255, 122, 107);
                    stato.Text = "Scrivi una cartella completa, per esempio " + Programma.CartellaPredefinita;
                    return;
                }
            }
            List<Process> aperti = Lavori.InEsecuzione(cartella);
            if (aperti.Count > 0)
            {
                stato.ForeColor = Color.FromArgb(255, 122, 107);
                stato.Text = "Chiudi prima " + Programma.Nome + " e " + Programma.NomeReceiver + " (" + aperti.Count + " in esecuzione), poi riprova.";
                return;
            }
            stato.ForeColor = Programma.Tenue;
            vai.Enabled = false;
            chiudi.Enabled = false;
            bool desktop = installa && cDesktop.Checked;
            bool ffmpeg = installa && cFfmpeg.Checked;
            bool dati = !installa && cDati.Checked;
            bool zero = installa && cZero.Checked;
            if (campo != null)
            {
                campo.Enabled = false;
            }
            var filo = new Thread(() =>
            {
                string errore = null;
                try
                {
                    if (installa)
                    {
                        if (zero)
                        {
                            Lavori.CancellaDati();
                        }
                        Lavori.Installa(cartella, desktop, ffmpeg, Avanza);
                    }
                    else
                    {
                        Avanza(0.5, "Rimuovo i file…");
                        Lavori.Disinstalla(cartella, dati);
                    }
                }
                catch (Exception ex)
                {
                    errore = ex.Message;
                }
                BeginInvoke(new Action(() => Finito(errore)));
            });
            filo.IsBackground = true;
            filo.Start();
        }

        private void Finito(string errore)
        {
            chiudi.Enabled = true;
            if (errore != null)
            {
                stato.ForeColor = Color.FromArgb(255, 122, 107);
                stato.Text = (installa ? "Installazione non riuscita: " : "Disinstallazione non riuscita: ") + errore;
                vai.Enabled = true;
                if (campo != null)
                {
                    campo.Enabled = true;
                }
                return;
            }
            fatto = true;
            barraPiena.Width = barra.Width;
            stato.ForeColor = Color.FromArgb(127, 217, 154);
            stato.Text = installa
                ? "Installato in " + cartella + ". Lo trovi nel menu Start" + (cDesktop.Checked ? " e sul desktop." : ".")
                : "Rimosso da questo utente.";
            vai.Enabled = true;
            vai.Text = "Fine";
            chiudi.Visible = false;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            if (!fatto)
            {
                return;
            }
            if (installa && cAvvia.Checked)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(Path.Combine(cartella, Programma.ExeDirector)) { WorkingDirectory = cartella, UseShellExecute = true });
                }
                catch
                {
                }
            }
            if (!installa)
            {
                Lavori.CancellaSeStesso();
            }
        }
    }
}
