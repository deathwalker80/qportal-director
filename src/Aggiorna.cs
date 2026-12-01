using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace QPortalDirector
{
    /* Controllo degli aggiornamenti sulle release pubbliche di GitHub.
       Questa classe non dipende da Windows: legge l'elenco delle release (gia' trasformato in dizionari ed elenchi),
       sceglie la piu' recente pubblicata e dice se e' piu' nuova della versione in uso. */
    internal sealed class Rilascio
    {
        public string Versione = "";
        public string Etichetta = "";
        public string Pagina = "";
        public string Note = "";
        public string SetupUrl = "";
        public string SetupNome = "";
        public long SetupPeso;
        public string SetupSha256 = "";
    }

    internal static class Aggiorna
    {
        public const string Deposito = "deathwalker80/qportal-director";
        public const string Elenco = "https://api.github.com/repos/" + Deposito + "/releases?per_page=20";
        public const string PaginaRilasci = "https://github.com/" + Deposito + "/releases";
        public const string RadiceScarico = "https://github.com/" + Deposito + "/releases/download/";

        /* "0.7.6 Beta", "v0.7.6-beta" -> { 0, 7, 6, 0 }; null se non c'e' un numero di versione */
        public static int[] Numeri(string testo)
        {
            Match m = Regex.Match(testo ?? "", @"(\d+)\.(\d+)(?:\.(\d+))?(?:\.(\d+))?");
            if (!m.Success)
            {
                return null;
            }
            var n = new int[4];
            for (int i = 0; i < 4; i++)
            {
                int v;
                n[i] = m.Groups[i + 1].Success && int.TryParse(m.Groups[i + 1].Value, out v) ? v : 0;
            }
            return n;
        }

        public static int Confronta(int[] a, int[] b)
        {
            for (int i = 0; i < 4; i++)
            {
                if (a[i] != b[i])
                {
                    return a[i] < b[i] ? -1 : 1;
                }
            }
            return 0;
        }

        private static string Campo(IDictionary<string, object> d, string k)
        {
            object v;
            return d != null && d.TryGetValue(k, out v) && v != null ? v.ToString() : "";
        }

        private static bool Vero(IDictionary<string, object> d, string k)
        {
            object v;
            return d != null && d.TryGetValue(k, out v) && v is bool && (bool)v;
        }

        /* la release pubblicata (non bozza) con il numero piu' alto; null se l'elenco e' vuoto o non valido */
        public static Rilascio Scegli(object radice)
        {
            var elenco = radice as IEnumerable;
            if (elenco == null || radice is string)
            {
                return null;
            }
            Rilascio migliore = null;
            int[] numMigliore = null;
            foreach (object o in elenco)
            {
                var d = o as IDictionary<string, object>;
                if (d == null || Vero(d, "draft"))
                {
                    continue;
                }
                string tag = Campo(d, "tag_name");
                int[] n = Numeri(tag);
                if (n == null)
                {
                    continue;
                }
                if (numMigliore != null && Confronta(n, numMigliore) <= 0)
                {
                    continue;
                }
                var r = new Rilascio
                {
                    Versione = n[0] + "." + n[1] + "." + n[2] + (n[3] > 0 ? "." + n[3] : ""),
                    Etichetta = Campo(d, "name").Length > 0 ? Campo(d, "name") : tag,
                    Pagina = Campo(d, "html_url"),
                    Note = Campo(d, "body")
                };
                object av;
                if (d.TryGetValue("assets", out av) && av is IEnumerable && !(av is string))
                {
                    foreach (object ao in (IEnumerable)av)
                    {
                        var a = ao as IDictionary<string, object>;
                        string nome = Campo(a, "name");
                        string url = Campo(a, "browser_download_url");
                        /* solo il programma di installazione, e solo se arriva dalle release di questo deposito */
                        if (nome.StartsWith("QPortalDirector_Setup", StringComparison.OrdinalIgnoreCase) &&
                            nome.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                            url.StartsWith(RadiceScarico, StringComparison.OrdinalIgnoreCase))
                        {
                            r.SetupUrl = url;
                            r.SetupNome = nome;
                            long peso;
                            long.TryParse(Campo(a, "size"), out peso);
                            r.SetupPeso = peso;
                            string impronta = Campo(a, "digest");
                            r.SetupSha256 = impronta.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? impronta.Substring(7).ToLowerInvariant() : "";
                            break;
                        }
                    }
                }
                migliore = r;
                numMigliore = n;
            }
            return migliore;
        }

        public static bool PiuNuova(Rilascio r, string versioneInUso)
        {
            int[] mia = Numeri(versioneInUso);
            int[] sua = r == null ? null : Numeri(r.Versione);
            return mia != null && sua != null && Confronta(sua, mia) > 0;
        }

        private static HttpWebRequest Richiesta(string url, int attesaMs)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var q = (HttpWebRequest)WebRequest.Create(url);
            q.UserAgent = "QPortalDirector";
            q.Accept = "application/vnd.github+json";
            q.Timeout = attesaMs;
            q.ReadWriteTimeout = attesaMs;
            q.AllowAutoRedirect = true;
            return q;
        }

        /* testo JSON dell'elenco delle release; eccezione se la rete non c'e' o GitHub non risponde */
        public static string LeggiElenco()
        {
            using (var r = (HttpWebResponse)Richiesta(Elenco, 8000).GetResponse())
            using (var s = new StreamReader(r.GetResponseStream()))
            {
                return s.ReadToEnd();
            }
        }

        /* scarica il programma di installazione; avanza(frazione 0-1) puo' essere null. Controlla peso e impronta SHA-256 */
        public static void Scarica(Rilascio r, string file, Action<double> avanza)
        {
            if (r == null || !r.SetupUrl.StartsWith(RadiceScarico, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Indirizzo di scarico non valido");
            }
            string tmp = file + ".parte";
            long letti = 0;
            using (var risposta = (HttpWebResponse)Richiesta(r.SetupUrl, 30000).GetResponse())
            using (Stream da = risposta.GetResponseStream())
            using (var a = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            {
                long totale = r.SetupPeso > 0 ? r.SetupPeso : Math.Max(1, risposta.ContentLength);
                byte[] pezzo = new byte[1 << 16];
                int n;
                while ((n = da.Read(pezzo, 0, pezzo.Length)) > 0)
                {
                    a.Write(pezzo, 0, n);
                    letti += n;
                    if (avanza != null)
                    {
                        avanza(Math.Min(1.0, (double)letti / totale));
                    }
                }
            }
            if (r.SetupPeso > 0 && letti != r.SetupPeso)
            {
                File.Delete(tmp);
                throw new IOException("Scarico incompleto (" + letti + " byte su " + r.SetupPeso + ")");
            }
            if (r.SetupSha256.Length == 64)
            {
                string mia;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var f = File.OpenRead(tmp))
                {
                    mia = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
                }
                if (mia != r.SetupSha256)
                {
                    File.Delete(tmp);
                    throw new IOException("Il file scaricato non corrisponde all'impronta pubblicata: scartato");
                }
            }
            if (File.Exists(file))
            {
                File.Delete(file);
            }
            File.Move(tmp, file);
        }
    }
}
