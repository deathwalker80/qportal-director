using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace QPortalDirector
{
    /* aggiornamenti: controllo sulle release di GitHub e, per la versione installata, scarico e avvio dell'installazione.
       Non parte mai nulla da solo: il controllo informa, l'installazione la chiede l'utente dalla regia. */
    internal sealed partial class Director
    {
        private Rilascio updUltimo;
        private int updInCorso;

        /* versione installata (con il programma di installazione) o portatile (exe copiato a mano)? */
        private static bool Installato()
        {
            try
            {
                return File.Exists(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "Disinstalla.exe"));
            }
            catch
            {
                return false;
            }
        }

        private void StatoAggiornamento(string stato, bool manuale, Rilascio r, string errore, double pct)
        {
            var o = new Dictionary<string, object>
            {
                ["host"] = "upd",
                ["stato"] = stato,
                ["manuale"] = manuale,
                ["ver"] = r == null ? "" : r.Versione,
                ["note"] = r == null ? "" : (r.Note.Length > 1200 ? r.Note.Substring(0, 1200) + "…" : r.Note),
                ["setup"] = r != null && r.SetupUrl.Length > 0,
                ["installato"] = Installato(),
                ["err"] = errore ?? "",
                ["pct"] = pct
            };
            regia.BeginInvoke(new Action(() => AllaRegia(o)));
        }

        private void ControllaAggiornamenti(bool manuale)
        {
            if (Interlocked.Exchange(ref updInCorso, 1) == 1)
            {
                return;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var lettore = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
                    Rilascio r = Aggiorna.Scegli(lettore.DeserializeObject(Aggiorna.LeggiElenco()));
                    updUltimo = r;
                    StatoAggiornamento(Aggiorna.PiuNuova(r, Program.Versione) ? "nuova" : "aggiornato", manuale, r, null, 0);
                }
                catch (Exception ex)
                {
                    /* all'avvio, senza rete, non si dice nulla: molti computer non escono su Internet */
                    if (manuale)
                    {
                        StatoAggiornamento("errore", true, null, ex.Message, 0);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref updInCorso, 0);
                }
            });
        }

        private void InstallaAggiornamento()
        {
            Rilascio r = updUltimo;
            if (r == null || r.SetupUrl.Length == 0 || !Aggiorna.PiuNuova(r, Program.Versione) || !Installato())
            {
                return;
            }
            if (Interlocked.Exchange(ref updInCorso, 1) == 1)
            {
                return;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string file = Path.Combine(Path.GetTempPath(), "QPortalDirector_Setup_" + r.Versione + ".exe");
                    DateTime ultimo = DateTime.MinValue;
                    Aggiorna.Scarica(r, file, p =>
                    {
                        if ((DateTime.UtcNow - ultimo).TotalMilliseconds > 400)
                        {
                            ultimo = DateTime.UtcNow;
                            StatoAggiornamento("scarico", true, r, null, p);
                        }
                    });
                    StatoAggiornamento("pronto", true, r, null, 1);
                    Process.Start(new ProcessStartInfo(file, "/AGGIORNA") { UseShellExecute = false });
                    regia.BeginInvoke(new Action(() => Application.Exit()));
                }
                catch (Exception ex)
                {
                    StatoAggiornamento("errore", true, null, ex.Message, 0);
                }
                finally
                {
                    Interlocked.Exchange(ref updInCorso, 0);
                }
            });
        }

        private void ApriPaginaAggiornamento()
        {
            try
            {
                string url = updUltimo != null && updUltimo.Pagina.StartsWith("https://github.com/" + Aggiorna.Deposito + "/", StringComparison.OrdinalIgnoreCase)
                    ? updUltimo.Pagina
                    : Aggiorna.PaginaRilasci;
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Avviso("Pagina degli aggiornamenti non aperta: " + ex.Message, true);
            }
        }
    }
}
