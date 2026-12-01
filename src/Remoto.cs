using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace QPortalDirector
{
    /* uscite remote in LAN: lato regia (trasmettitore) e lato schermo lontano (ricevitore) */
    internal sealed partial class Director
    {
        private Trasmettitore tx;
        private Ricevitore rx;
        private bool remotiRiaperti;

        private static readonly string[] EstEscluse = { ".exe", ".dll", ".zip", ".7z", ".rar", ".msi", ".bak", ".tmp", ".qpd", ".parziale", ".lnk", ".ini", ".db" };

        /* ------------------------------------------------------------------ regia */

        private void AvviaTrasmettitore()
        {
            tx = new Trasmettitore(Environment.MachineName);
            tx.Manifesto = ManifestoRemoto;
            tx.Cambiato += () => DallaRete(() =>
            {
                StatoRemoti();
                AggiornaFlusso();
            });
            object q;
            if (LeggiImp().TryGetValue("qualita", out q) && q is int && ((int)q == 3 || (int)q == 12))
            {
                qualita = (int)q;
            }
            tx.Su += (id, testo) => DallaRete(() => DalRemoto(id, testo));
        }

        private void DallaRete(Action a)
        {
            try
            {
                if (!chiusura && regia.IsHandleCreated)
                {
                    regia.BeginInvoke(a);
                }
            }
            catch
            {
            }
        }

        /* file da tenere uguali sui ricevitori: tutta la cartella della presentazione (non programmi, archivi,
           registrazioni e salvataggi) piu' la pagina del programma, cosi' il ricevitore mostra sempre questa versione */
        private List<VoceFile> ManifestoRemoto()
        {
            var l = new List<VoceFile>();
            try
            {
                var app = new FileInfo(Path.Combine(CartellaApp, "index.html"));
                l.Add(new VoceFile { Rel = Rete.VoceApp, Percorso = app.FullName, Dim = app.Length, Tempo = app.LastWriteTimeUtc.Ticks });
            }
            catch
            {
            }
            /* il receiver e' un monitor: riceve solo la pagina del programma, il resto arriva in streaming */
            return l;
        }

        private void FileRemoti(string radice, string cartella, int livello, List<VoceFile> l)
        {
            if (l.Count > 5000)
            {
                return;
            }
            try
            {
                foreach (string f in Directory.GetFiles(cartella))
                {
                    var fi = new FileInfo(f);
                    if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        continue;
                    }
                    if (EstEscluse.Contains(fi.Extension.ToLowerInvariant()) || fi.Name.Equals(FileScaletta, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string rel = f.Substring(radice.Length).TrimStart('\\', '/').Replace('\\', '/');
                    l.Add(new VoceFile { Rel = rel, Percorso = f, Dim = fi.Length, Tempo = fi.LastWriteTimeUtc.Ticks });
                }
                if (livello >= 4)
                {
                    return;
                }
                foreach (string c in Directory.GetDirectories(cartella))
                {
                    string nome = Path.GetFileName(c);
                    if (nome.StartsWith(".") || nome.Equals(CartellaRec, StringComparison.OrdinalIgnoreCase) ||
                        nome.StartsWith("Q-Portal Director", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if ((new DirectoryInfo(c).Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        continue;
                    }
                    FileRemoti(radice, c, livello + 1, l);
                }
            }
            catch
            {
            }
        }

        private void StatoRemoti()
        {
            var lista = new List<Dictionary<string, object>>();
            foreach (Remoto r in tx.Elenco())
            {
                lista.Add(new Dictionary<string, object>
                {
                    ["id"] = r.Id,
                    ["ip"] = r.Ip,
                    ["porta"] = r.Porta,
                    ["nome"] = r.Nome,
                    ["stato"] = r.Stato,
                    ["nota"] = r.Nota,
                    ["voluto"] = r.Voluto,
                    ["muto"] = r.Muto
                });
            }
            AllaRegia(new Dictionary<string, object>
            {
                ["host"] = "remoti",
                ["list"] = lista,
                ["flusso"] = flussoFf != null,
                ["enc"] = flussoFf != null ? NomeCompressore() : "",
                ["q"] = qualita,
                ["ips"] = Rete.Indirizzi().Select(a => a.ToString()).ToList()
            });
        }

        /* messaggio dalla pagina di uscita di un ricevitore */
        private void DalRemoto(string id, string testo)
        {
            if (regia.Web.CoreWebView2 == null)
            {
                return;
            }
            if (testo.Contains("\"t\":\"ready\""))
            {
                /* uscita remota appena partita: la regia le manda lo stato attuale, senza toccare le altre */
                AllaRegia(new Dictionary<string, object> { ["host"] = "remoteReady", ["id"] = id });
                return;
            }
            /* senza uscita locale la prima uscita remota pronta fa da riferimento (tempi del video, fine voce) */
            bool locale = uscitaPronta && uscita.Visible;
            Remoto primo = tx.Elenco().FirstOrDefault(r => r.Pronto);
            if (!locale && primo != null && primo.Id == id)
            {
                regia.Web.CoreWebView2.PostWebMessageAsJson(testo);
            }
        }

        private void SalvaRemoti()
        {
            var l = new ArrayList();
            foreach (Remoto r in tx.Elenco().Where(x => x.Voluto))
            {
                l.Add(new Dictionary<string, object> { ["ip"] = r.Ip, ["porta"] = r.Porta, ["codice"] = r.Codice, ["nome"] = r.Nome, ["muto"] = r.Muto });
            }
            ScriviImp("remoti", l);
        }

        /* i ricevitori usati l'ultima volta si ricollegano da soli */
        private void RiapriRemoti()
        {
            if (remotiRiaperti || tx == null)
            {
                return;
            }
            remotiRiaperti = true;
            object o;
            if (LeggiImp().TryGetValue("remoti", out o) && o is IEnumerable)
            {
                foreach (object x in (IEnumerable)o)
                {
                    var d = x as Dictionary<string, object>;
                    if (d != null)
                    {
                        tx.Collega(Testo(d, "ip"), Intero(d, "porta"), Testo(d, "codice"), Vero(d, "muto"));
                    }
                }
            }
            tx.Cerca();
        }

        private void ComandoRemoto(string cmd, Dictionary<string, object> d)
        {
            if (tx == null)
            {
                return;
            }
            switch (cmd)
            {
                case "remScan":
                    tx.Cerca();
                    break;
                case "remConnect":
                    tx.Collega(Testo(d, "ip"), Intero(d, "porta"), Testo(d, "code"));
                    SalvaRemoti();
                    break;
                case "remDisconnect":
                    tx.Scollega(Testo(d, "id"), Vero(d, "forget"));
                    SalvaRemoti();
                    break;
                case "remSync":
                    tx.Riallinea();
                    break;
                case "remMute":
                    tx.Muta(Testo(d, "id"), Vero(d, "on"));
                    SalvaRemoti();
                    break;
                case "remQuality":
                    {
                        int q = Intero(d, "q");
                        qualita = q == 3 || q == 12 ? q : 6;
                        ScriviImp("qualita", qualita);
                        FermaFlusso();
                        AggiornaFlusso();
                        StatoRemoti();
                    }
                    break;
                case "remState":
                    RiapriRemoti();
                    StatoRemoti();
                    break;
            }
        }

        /* ------------------------------------------------------------------ ricevitore */

        private void AvviaRicevitore()
        {
            /* la finestra della regia non si mostra mai: serve solo come appoggio */
            IntPtr appoggio = regia.Handle;
            MainForm = uscita;
            uscita.Text = Program.NomeReceiver;
            uscita.FormClosing += (s, e) =>
            {
                chiusura = true;
                if (rx != null)
                {
                    rx.Ferma();
                }
            };
            progetto = Path.Combine(Dati, "presentazione");
            Directory.CreateDirectory(progetto);

            Screen schermo = Screen.AllScreens.FirstOrDefault(s => !s.Primary) ?? Screen.PrimaryScreen;
            uscita.APienoSchermo(schermo);
            uscita.Attesa.Visible = true;
            uscita.Attesa.BringToFront();
            uscita.Attesa.Text = Program.NomeReceiver + "\n\navvio…";
            uscita.Shown += async (s, e) => await AvviaRicevitoreAsync();
            uscita.Show();
        }

        private string codiceRic;
        private bool monPronto;
        private string monTesta;
        private string monMuto;

        /* la pagina monitor del receiver e' pronta: se l'intestazione del flusso e' gia' arrivata gliela si da' */
        private void MonitorPronto()
        {
            monPronto = true;
            if (uscita.Web.CoreWebView2 == null)
            {
                return;
            }
            if (monMuto != null)
            {
                uscita.Web.CoreWebView2.PostWebMessageAsJson(monMuto);
            }
            if (monTesta != null)
            {
                uscita.Web.CoreWebView2.PostWebMessageAsString(monTesta);
            }
        }

        private void TestoAttesa(string stato)
        {
            string ip = string.Join("     ", Rete.Indirizzi().Select(a => a.ToString()));
            uscita.Attesa.Text = Program.NomeReceiver.ToUpperInvariant() + " " + Program.Versione + "\n\n" +
                Environment.MachineName + "\n" +
                "Indirizzo:  " + (ip.Length > 0 ? ip : "nessuna rete") + "     Porta:  " + (rx != null ? rx.Porta.ToString() : "-") + "\n\n" +
                "CODICE   " + codiceRic + "\n\n" +
                stato + "\n\n" +
                "Sulla regia (Q-Portal Director): scheda Uscita · Monitor di rete · CERCA.   Per chiudere: Alt+F4";
        }

        private async Task AvviaRicevitoreAsync()
        {
            try
            {
                Dictionary<string, object> imp = LeggiImp();
                codiceRic = Testo(imp, "codice");
                if (codiceRic.Length != 4)
                {
                    codiceRic = new Random().Next(1000, 10000).ToString();
                    ScriviImp("codice", codiceRic);
                }

                var opzioni = new CoreWebView2EnvironmentOptionsRic();
                ambiente = await opzioni.Crea(CartellaWebView);
                await uscita.Web.EnsureCoreWebView2Async(ambiente);
                await Configura(uscita.Web.CoreWebView2);
                await PreparaSito();

                rx = new Ricevitore(progetto, CartellaApp, Environment.MachineName, codiceRic);
                rx.Stato += (testo, collegato) => SulRicevitore(() =>
                {
                    TestoAttesa(testo);
                });
                rx.Pronto += () => SulRicevitore(async () =>
                {
                    await ImpostaAvvio(uscita.Web.CoreWebView2);
                    monPronto = false;
                    monTesta = null;
                    uscitaPronta = true;
                    uscita.Web.CoreWebView2.Navigate(UrlMonitor);
                    uscita.Attesa.Visible = false;
                });
                rx.Video += (tipo, dati) =>
                {
                    /* la conversione si fa qui, fuori dal filo della finestra */
                    string testo = (char)tipo + Convert.ToBase64String(dati);
                    SulRicevitore(() =>
                    {
                        if (!uscitaPronta)
                        {
                            return;
                        }
                        if (tipo != 'V')
                        {
                            monTesta = testo;
                        }
                        if (monPronto)
                        {
                            uscita.Web.CoreWebView2.PostWebMessageAsString(testo);
                        }
                    });
                };
                rx.Comando += testo => SulRicevitore(() =>
                {
                    if (testo.Contains("\"mon\":\"mute\""))
                    {
                        /* audio di questo receiver acceso o spento dalla regia: vale anche se la pagina non e' ancora pronta */
                        monMuto = testo;
                        if (monPronto)
                        {
                            uscita.Web.CoreWebView2.PostWebMessageAsJson(testo);
                        }
                        return;
                    }
                    if (!uscitaPronta)
                    {
                        return;
                    }
                    if (testo.Contains("\"host\":\"web\""))
                    {
                        /* comando della regia per la pagina web in onda */
                        var d = json.Deserialize<Dictionary<string, object>>(testo);
                        var nulla = ComandoWeb("web", d);
                        return;
                    }
                    uscita.Web.CoreWebView2.PostWebMessageAsJson(testo);
                });
                rx.Scollegato += () => SulRicevitore(() =>
                {
                    uscitaPronta = false;
                    monPronto = false;
                    NascondiSito();
                    uscita.Web.CoreWebView2.Navigate("about:blank");
                    uscita.Attesa.Visible = true;
                    uscita.Attesa.BringToFront();
                });

                if (!rx.Avvia())
                {
                    TestoAttesa("ERRORE: le porte " + string.Join(", ", Rete.Porte) + " sono tutte occupate su questo computer");
                    return;
                }
                TestoAttesa("In attesa della regia");
                uscita.Activate();

                if (!Vero(imp, "firewallChiesto"))
                {
                    ScriviImp("firewallChiesto", true);
                    ApriFirewall();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(uscita, "Avvio del receiver non riuscito:\n\n" + ex.Message, Program.NomeReceiver,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void SulRicevitore(Action a)
        {
            try
            {
                if (!chiusura && uscita.IsHandleCreated)
                {
                    uscita.BeginInvoke(a);
                }
            }
            catch
            {
            }
        }

        /* regola del firewall di Windows per ricevere il collegamento della regia (serve un amministratore) */
        private void ApriFirewall()
        {
            DialogResult r = MessageBox.Show(uscita,
                "Per farsi trovare dalla regia questo computer deve accettare il collegamento in arrivo.\n\n" +
                "Aprire ora il firewall di Windows per " + Program.NomeReceiver + "? (serve un amministratore)\n\n" +
                "Se scegli No e la regia non trova questo receiver, chiedi all'amministratore di consentire il programma nel firewall.",
                Program.NomeReceiver, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes)
            {
                return;
            }
            try
            {
                string exe = Application.ExecutablePath;
                string regola = "Q-Portal Receiver";
                string comandi = "/c netsh advfirewall firewall delete rule name=\"" + regola + "\" & " +
                    "netsh advfirewall firewall add rule name=\"" + regola + "\" dir=in action=allow program=\"" + exe + "\" enable=yes profile=any";
                Process.Start(new ProcessStartInfo("cmd.exe", comandi)
                {
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            catch
            {
                /* richiesta di amministratore annullata */
            }
        }
    }

    /* creazione dell'ambiente WebView2 del ricevitore (stesse opzioni della regia) */
    internal sealed class CoreWebView2EnvironmentOptionsRic
    {
        public async Task<Microsoft.Web.WebView2.Core.CoreWebView2Environment> Crea(string cartella)
        {
            var o = new Microsoft.Web.WebView2.Core.CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
            return await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, cartella, o);
        }
    }
}
