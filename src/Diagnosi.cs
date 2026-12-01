using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace QPortalDirector
{
    /* diagnostica: misure del computer (processore, memoria, schede video, schermi) per capire se regge la regia.
       Ogni misura e' isolata: se una non si riesce a leggere resta vuota, le altre arrivano lo stesso. */
    internal sealed partial class Director
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Tempo
        {
            public uint Basso;
            public uint Alto;

            public ulong Valore
            {
                get { return ((ulong)Alto << 32) | Basso; }
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private sealed class StatoMemoria
        {
            public uint Lunghezza = (uint)Marshal.SizeOf(typeof(StatoMemoria));
            public uint Carico;
            public ulong TotaleFisica;
            public ulong LiberaFisica;
            public ulong TotalePaginazione;
            public ulong LiberaPaginazione;
            public ulong TotaleVirtuale;
            public ulong LiberaVirtuale;
            public ulong LiberaEstesa;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out Tempo fermo, out Tempo nucleo, out Tempo utente);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx([In, Out] StatoMemoria stato);

        private ulong diagFermo;
        private ulong diagTotale;
        private TimeSpan diagProc;
        private DateTime diagQuando = DateTime.MinValue;
        private Dictionary<string, object> diagFisso;

        /* carico del processore di tutto il computer (0-100) dall'ultima lettura; -1 alla prima */
        private double CaricoProcessore()
        {
            Tempo f, n, u;
            if (!GetSystemTimes(out f, out n, out u))
            {
                return -1;
            }
            /* il tempo "nucleo" comprende gia' quello fermo */
            ulong fermo = f.Valore;
            ulong totale = n.Valore + u.Valore;
            double esito = -1;
            if (diagTotale != 0 && totale > diagTotale)
            {
                esito = 100.0 * (1.0 - (double)(fermo - diagFermo) / (totale - diagTotale));
                esito = Math.Max(0, Math.Min(100, esito));
            }
            diagFermo = fermo;
            diagTotale = totale;
            return esito;
        }

        /* quota di processore usata dal solo programma principale (la grafica gira nei processi del motore WebView2,
           che qui non sono compresi: per quelli vale il carico totale) */
        private double CaricoProgramma()
        {
            try
            {
                TimeSpan ora = Process.GetCurrentProcess().TotalProcessorTime;
                DateTime adesso = DateTime.UtcNow;
                double esito = -1;
                if (diagQuando != DateTime.MinValue)
                {
                    double trascorsi = (adesso - diagQuando).TotalMilliseconds * Environment.ProcessorCount;
                    if (trascorsi > 0)
                    {
                        esito = Math.Max(0, Math.Min(100, 100.0 * (ora - diagProc).TotalMilliseconds / trascorsi));
                    }
                }
                diagProc = ora;
                diagQuando = adesso;
                return esito;
            }
            catch
            {
                return -1;
            }
        }

        private static string Registro(RegistryKey radice, string chiave, string nome)
        {
            try
            {
                using (RegistryKey k = radice.OpenSubKey(chiave))
                {
                    object v = k == null ? null : k.GetValue(nome);
                    return v == null ? "" : v.ToString().Trim();
                }
            }
            catch
            {
                return "";
            }
        }

        /* schede video: dal registro di Windows (classe "Display"), senza passare da WMI */
        private static List<string> SchedeVideo()
        {
            var esito = new List<string>();
            const string classe = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(classe))
                {
                    if (k == null)
                    {
                        return esito;
                    }
                    foreach (string sotto in k.GetSubKeyNames())
                    {
                        if (sotto.Length != 4)
                        {
                            continue;
                        }
                        string nome = Registro(Registry.LocalMachine, classe + "\\" + sotto, "DriverDesc");
                        string driver = Registro(Registry.LocalMachine, classe + "\\" + sotto, "DriverVersion");
                        string data = Registro(Registry.LocalMachine, classe + "\\" + sotto, "DriverDate");
                        if (nome.Length > 0)
                        {
                            string riga = nome + (driver.Length > 0 ? " - driver " + driver : "") + (data.Length > 0 ? " del " + data : "");
                            if (!esito.Contains(riga))
                            {
                                esito.Add(riga);
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return esito;
        }

        /* dati che non cambiano mentre il programma gira: letti una volta sola */
        private Dictionary<string, object> DiagnosiFissa()
        {
            if (diagFisso != null)
            {
                return diagFisso;
            }
            var d = new Dictionary<string, object>();
            const string cpu = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";
            d["cpuNome"] = Registro(Registry.LocalMachine, cpu, "ProcessorNameString");
            d["cpuMhz"] = Registro(Registry.LocalMachine, cpu, "~MHz");
            d["core"] = Environment.ProcessorCount;
            const string win = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
            d["win"] = (Registro(Registry.LocalMachine, win, "ProductName") + " " +
                Registro(Registry.LocalMachine, win, "DisplayVersion") + " build " +
                Registro(Registry.LocalMachine, win, "CurrentBuild")).Trim();
            d["gpu"] = SchedeVideo();
            string motore = "";
            try
            {
                motore = CoreWebView2Environment.GetAvailableBrowserVersionString();
            }
            catch
            {
            }
            d["wv2"] = motore ?? "";
            d["ver"] = Program.Versione;
            d["pc"] = Environment.MachineName;
            diagFisso = d;
            return d;
        }

        private List<string> DiagnosiSchermi()
        {
            var esito = new List<string>();
            try
            {
                foreach (Screen s in Screen.AllScreens)
                {
                    esito.Add(s.Bounds.Width + " x " + s.Bounds.Height + (s.Primary ? " (principale)" : "") +
                        (uscita != null && uscita.Visible && Screen.FromControl(uscita).DeviceName == s.DeviceName ? " - USCITA" : ""));
                }
            }
            catch
            {
            }
            return esito;
        }

        /* risposta alla pagina della regia: una lettura */
        private void MandaDiagnosi()
        {
            var o = new Dictionary<string, object>(DiagnosiFissa());
            o["host"] = "diag";
            o["cpu"] = Math.Round(CaricoProcessore(), 1);
            o["cpuProg"] = Math.Round(CaricoProgramma(), 1);
            try
            {
                var m = new StatoMemoria();
                if (GlobalMemoryStatusEx(m))
                {
                    o["ramTot"] = Math.Round(m.TotaleFisica / 1048576.0);
                    o["ramLib"] = Math.Round(m.LiberaFisica / 1048576.0);
                }
            }
            catch
            {
            }
            try
            {
                o["ramProg"] = Math.Round(Process.GetCurrentProcess().WorkingSet64 / 1048576.0);
            }
            catch
            {
            }
            o["schermi"] = DiagnosiSchermi();
            string ff = null;
            try
            {
                ff = TrovaFfmpeg(progetto);
            }
            catch
            {
            }
            o["ffmpeg"] = ff != null;
            o["enc"] = flussoEnc ?? "";
            o["rec"] = recFf != null;
            AllaRegia(o);
        }

        /* rapporto di diagnostica: file di testo nella cartella della presentazione (o sul desktop se non c'e') */
        private void SalvaDiagnosi(string testo)
        {
            try
            {
                string dir = progetto != null && Directory.Exists(progetto)
                    ? progetto
                    : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string file = Path.Combine(dir, "Diagnostica_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + ".txt");
                File.WriteAllText(file, testo.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(true));
                Avviso("Rapporto di diagnostica salvato: " + file, false);
            }
            catch (Exception ex)
            {
                Avviso("Rapporto di diagnostica non salvato: " + ex.Message, true);
            }
        }
    }
}
