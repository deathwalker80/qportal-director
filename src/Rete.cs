using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace QPortalDirector
{
    /* Uscita remota in LAN.
       - Il RICEVITORE (computer collegato allo schermo lontano) resta in ascolto: TCP per il collegamento,
         UDP sulla stessa porta per farsi trovare.
       - Il TRASMETTITORE (la regia) cerca i ricevitori, si collega, allinea i file della presentazione
         e poi inoltra gli stessi comandi che manda all'uscita locale.
       Trame: 1 byte tipo ('T' testo, 'D' dati) + 4 byte lunghezza (big endian) + contenuto.
       I testi sono righe con i campi separati da tabulazione: nessuna libreria esterna. */
    internal static class Rete
    {
        public const string Protocollo = "QPD1";
        public static readonly int[] Porte = { 443, 8443, 47700 };
        public const string VoceApp = "@app/index.html";
        public const int Blocco = 64 * 1024;

        public static string Pulisci(string s)
        {
            return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        /* percorso relativo ricevuto dalla rete: mai fuori dalla cartella di destinazione */
        public static bool Sicuro(string rel)
        {
            if (string.IsNullOrEmpty(rel) || rel.Length > 400)
            {
                return false;
            }
            if (rel.IndexOf(':') >= 0 || rel.IndexOf('\\') >= 0 || rel.StartsWith("/") || rel.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return false;
            }
            return rel.Split('/').All(p => p.Length > 0 && p != "." && p != "..");
        }

        public static List<IPAddress> Indirizzi()
        {
            var l = new List<IPAddress>();
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    {
                        continue;
                    }
                    foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily == AddressFamily.InterNetwork && !u.Address.ToString().StartsWith("169.254."))
                        {
                            l.Add(u.Address);
                        }
                    }
                }
            }
            catch
            {
            }
            return l;
        }
    }

    internal sealed class VoceFile
    {
        public string Rel;
        public string Percorso;
        public long Dim;
        public long Tempo;
    }

    /* collegamento a trame, scritture serializzate */
    internal sealed class Canale : IDisposable
    {
        private readonly TcpClient tcp;
        private readonly NetworkStream st;
        private readonly object scrivi = new object();
        public volatile bool Chiuso;
        public long UltimoArrivo = Environment.TickCount;

        public Canale(TcpClient c)
        {
            tcp = c;
            tcp.NoDelay = true;
            tcp.SendTimeout = 15000;
            st = tcp.GetStream();
        }

        public string Remoto
        {
            get
            {
                try
                {
                    return ((IPEndPoint)tcp.Client.RemoteEndPoint).Address.ToString();
                }
                catch
                {
                    return "";
                }
            }
        }

        public bool Testo(string s)
        {
            return Invia((byte)'T', Encoding.UTF8.GetBytes(s), -1);
        }

        public bool Invia(byte tipo, byte[] dati, int quanti)
        {
            if (Chiuso)
            {
                return false;
            }
            int n = quanti < 0 ? dati.Length : quanti;
            var testa = new byte[5];
            testa[0] = tipo;
            testa[1] = (byte)(n >> 24);
            testa[2] = (byte)(n >> 16);
            testa[3] = (byte)(n >> 8);
            testa[4] = (byte)n;
            try
            {
                lock (scrivi)
                {
                    st.Write(testa, 0, 5);
                    if (n > 0)
                    {
                        st.Write(dati, 0, n);
                    }
                }
                return true;
            }
            catch
            {
                Dispose();
                return false;
            }
        }

        private bool Pieno(byte[] b, int n)
        {
            int fatto = 0;
            while (fatto < n)
            {
                int r = st.Read(b, fatto, n - fatto);
                if (r <= 0)
                {
                    return false;
                }
                fatto += r;
            }
            return true;
        }

        /* blocca finche' arriva una trama; false = collegamento finito */
        public bool Leggi(out byte tipo, out byte[] dati)
        {
            tipo = 0;
            dati = null;
            try
            {
                var testa = new byte[5];
                if (!Pieno(testa, 5))
                {
                    return false;
                }
                int n = (testa[1] << 24) | (testa[2] << 16) | (testa[3] << 8) | testa[4];
                if (n < 0 || n > 64 * 1024 * 1024)
                {
                    return false;
                }
                var b = new byte[n];
                if (n > 0 && !Pieno(b, n))
                {
                    return false;
                }
                tipo = testa[0];
                dati = b;
                UltimoArrivo = Environment.TickCount;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            Chiuso = true;
            try
            {
                tcp.Close();
            }
            catch
            {
            }
        }
    }

    /* ====================================================================== RICEVITORE */

    internal sealed class Ricevitore
    {
        private readonly string cache;
        private readonly string cartellaApp;
        private readonly string nome;
        private TcpListener ascolto;
        private UdpClient udp;
        private Canale attivo;
        private volatile bool fermo;
        private readonly object blocco = new object();

        public string Codice;
        public int Porta;

        /* testo di stato per lo schermo di attesa; collegato = c'e' una regia */
        public event Action<string, bool> Stato;
        /* file allineati: l'uscita puo' (ri)partire */
        public event Action Pronto;
        /* comando per la pagina di uscita (JSON) */
        public event Action<string> Comando;
        /* flusso video della regia: 'I'/'i' = intestazione (con/senza audio), 'V' = frammento */
        public event Action<byte, byte[]> Video;
        public event Action Scollegato;

        public Ricevitore(string cartellaCache, string cartellaApp, string nome, string codice)
        {
            cache = cartellaCache;
            this.cartellaApp = cartellaApp;
            this.nome = Rete.Pulisci(nome);
            Codice = codice;
        }

        public bool Avvia()
        {
            foreach (int p in Rete.Porte)
            {
                try
                {
                    var l = new TcpListener(IPAddress.Any, p);
                    l.Server.ExclusiveAddressUse = true;
                    l.Start();
                    ascolto = l;
                    Porta = p;
                    break;
                }
                catch
                {
                }
            }
            if (ascolto == null)
            {
                return false;
            }
            try
            {
                udp = new UdpClient(new IPEndPoint(IPAddress.Any, Porta));
                new Thread(GiroUdp) { IsBackground = true, Name = "qpd-udp" }.Start();
            }
            catch
            {
                udp = null;
            }
            new Thread(GiroAscolto) { IsBackground = true, Name = "qpd-ascolto" }.Start();
            return true;
        }

        public void Ferma()
        {
            fermo = true;
            try
            {
                ascolto.Stop();
            }
            catch
            {
            }
            try
            {
                if (udp != null)
                {
                    udp.Close();
                }
            }
            catch
            {
            }
            Canale c = attivo;
            if (c != null)
            {
                c.Dispose();
            }
        }

        /* risposta alla ricerca della regia */
        private void GiroUdp()
        {
            while (!fermo)
            {
                try
                {
                    var da = new IPEndPoint(IPAddress.Any, 0);
                    byte[] b = udp.Receive(ref da);
                    if (Encoding.UTF8.GetString(b) == Rete.Protocollo + "?")
                    {
                        byte[] r = Encoding.UTF8.GetBytes(Rete.Protocollo + "!\t" + nome + "\t" + Porta);
                        udp.Send(r, r.Length, da);
                    }
                }
                catch
                {
                    if (fermo)
                    {
                        return;
                    }
                    Thread.Sleep(200);
                }
            }
        }

        private void GiroAscolto()
        {
            while (!fermo)
            {
                TcpClient t;
                try
                {
                    t = ascolto.AcceptTcpClient();
                }
                catch
                {
                    if (fermo)
                    {
                        return;
                    }
                    Thread.Sleep(200);
                    continue;
                }
                var c = new Canale(t);
                new Thread(() => Servi(c)) { IsBackground = true, Name = "qpd-regia" }.Start();
            }
        }

        public void Su(string json)
        {
            Canale c = attivo;
            if (c != null)
            {
                c.Testo("UP\t" + json);
            }
        }

        private void Servi(Canale c)
        {
            byte tipo;
            byte[] dati;
            bool mio = false;
            try
            {
                c.UltimoArrivo = Environment.TickCount;
                if (!c.Leggi(out tipo, out dati) || tipo != 'T')
                {
                    return;
                }
                string[] h = Encoding.UTF8.GetString(dati).Split('\t');
                if (h.Length < 4 || h[0] != "HELLO" || h[3] != Rete.Protocollo)
                {
                    c.Testo("NO\tVersione del programma diversa: aggiorna il ricevitore");
                    return;
                }
                if (h[1] != Codice)
                {
                    c.Testo("NO\tCodice sbagliato");
                    return;
                }
                /* una regia alla volta: la nuova prende il posto della precedente */
                lock (blocco)
                {
                    Canale prima = attivo;
                    attivo = c;
                    mio = true;
                    if (prima != null)
                    {
                        prima.Dispose();
                    }
                }
                string regia = h[2];
                c.Testo("OK\t" + nome);
                Dire("Collegato a " + regia + " · attendo i file", true);

                var hb = new Timer(_ =>
                {
                    c.Testo("HB");
                    if (unchecked(Environment.TickCount - c.UltimoArrivo) > 12000)
                    {
                        c.Dispose();
                    }
                }, null, 2000, 2000);
                try
                {
                    Ricevi(c, regia);
                }
                finally
                {
                    hb.Dispose();
                }
            }
            finally
            {
                c.Dispose();
                bool ero = false;
                lock (blocco)
                {
                    if (mio && attivo == c)
                    {
                        attivo = null;
                        ero = true;
                    }
                }
                if (ero && !fermo)
                {
                    Action s = Scollegato;
                    if (s != null)
                    {
                        s();
                    }
                    Dire("Regia scollegata · in attesa", false);
                }
            }
        }

        private void Dire(string s, bool collegato)
        {
            Action<string, bool> e = Stato;
            if (e != null)
            {
                e(s, collegato);
            }
        }

        private string Destinazione(string rel)
        {
            if (rel == Rete.VoceApp)
            {
                return Path.Combine(cartellaApp, "index.html");
            }
            return Path.Combine(cache, rel.Replace('/', Path.DirectorySeparatorChar));
        }

        private void Ricevi(Canale c, string regia)
        {
            byte tipo;
            byte[] dati;
            /* allineamento in corso */
            Queue<VoceFile> coda = null;
            string seq = null;
            int totale = 0;
            long byteTot = 0;
            long byteFatti = 0;
            VoceFile inArrivo = null;
            FileStream fs = null;
            long resta = 0;
            string tmp = null;

            Action prossimo = null;
            prossimo = () =>
            {
                if (coda.Count == 0)
                {
                    c.Testo("SYNCED\t" + seq);
                    Dire("Collegato a " + regia, true);
                    Action p = Pronto;
                    if (p != null)
                    {
                        p();
                    }
                    coda = null;
                    return;
                }
                inArrivo = coda.Dequeue();
                c.Testo("GET\t" + inArrivo.Rel);
                c.Testo("PROG\t" + (totale - coda.Count - 1) + "\t" + totale + "\t" + byteFatti + "\t" + byteTot);
                Dire("Collegato a " + regia + " · ricevo i file " + (totale - coda.Count) + " di " + totale, true);
            };

            try
            {
                while (c.Leggi(out tipo, out dati))
                {
                    if (tipo == 'I' || tipo == 'i' || tipo == 'V')
                    {
                        Action<byte, byte[]> ev = Video;
                        if (ev != null && coda == null)
                        {
                            ev(tipo, dati);
                        }
                        continue;
                    }
                    if (tipo == 'D')
                    {
                        if (fs == null)
                        {
                            continue;
                        }
                        fs.Write(dati, 0, dati.Length);
                        resta -= dati.Length;
                        byteFatti += dati.Length;
                        if (resta <= 0)
                        {
                            fs.Dispose();
                            fs = null;
                            string dest = Destinazione(inArrivo.Rel);
                            if (File.Exists(dest))
                            {
                                File.Delete(dest);
                            }
                            File.Move(tmp, dest);
                            File.SetLastWriteTimeUtc(dest, new DateTime(inArrivo.Tempo, DateTimeKind.Utc));
                            prossimo();
                        }
                        continue;
                    }
                    string t = Encoding.UTF8.GetString(dati);
                    int tab = t.IndexOf('\t');
                    string cmd = tab < 0 ? t : t.Substring(0, tab);
                    string arg = tab < 0 ? "" : t.Substring(tab + 1);
                    switch (cmd)
                    {
                        case "HB":
                            break;
                        case "M":
                            {
                                Action<string> e = Comando;
                                if (e != null && coda == null)
                                {
                                    e(arg);
                                }
                            }
                            break;
                        case "MAN":
                            {
                                if (fs != null)
                                {
                                    fs.Dispose();
                                    fs = null;
                                }
                                string[] righe = arg.Split('\n');
                                seq = righe[0];
                                var voluti = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                coda = new Queue<VoceFile>();
                                byteTot = 0;
                                byteFatti = 0;
                                for (int i = 1; i < righe.Length; i++)
                                {
                                    string[] f = righe[i].Split('\t');
                                    long dim;
                                    long tempo;
                                    if (f.Length < 3 || !long.TryParse(f[1], out dim) || !long.TryParse(f[2], out tempo))
                                    {
                                        continue;
                                    }
                                    if (f[0] != Rete.VoceApp && !Rete.Sicuro(f[0]))
                                    {
                                        continue;
                                    }
                                    string dest = Destinazione(f[0]);
                                    voluti.Add(Path.GetFullPath(dest));
                                    var fi = new FileInfo(dest);
                                    if (fi.Exists && fi.Length == dim && Math.Abs(fi.LastWriteTimeUtc.Ticks - tempo) < TimeSpan.TicksPerSecond * 3)
                                    {
                                        continue;
                                    }
                                    coda.Enqueue(new VoceFile { Rel = f[0], Dim = dim, Tempo = tempo });
                                    byteTot += dim;
                                }
                                /* la copia locale rispecchia la presentazione: cio' che non c'e' piu' si toglie */
                                Directory.CreateDirectory(cache);
                                foreach (string vecchio in Directory.GetFiles(cache, "*", SearchOption.AllDirectories))
                                {
                                    if (!voluti.Contains(Path.GetFullPath(vecchio)))
                                    {
                                        try
                                        {
                                            File.Delete(vecchio);
                                        }
                                        catch
                                        {
                                        }
                                    }
                                }
                                totale = coda.Count;
                                prossimo();
                            }
                            break;
                        case "FILE":
                            {
                                string[] f = arg.Split('\t');
                                long dim;
                                if (inArrivo == null || f.Length < 2 || f[0] != inArrivo.Rel || !long.TryParse(f[1], out dim))
                                {
                                    return;
                                }
                                string dest = Destinazione(inArrivo.Rel);
                                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                                tmp = dest + ".parziale";
                                fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, Rete.Blocco);
                                resta = dim;
                                inArrivo.Dim = dim;
                                if (dim == 0)
                                {
                                    fs.Dispose();
                                    fs = null;
                                    if (File.Exists(dest))
                                    {
                                        File.Delete(dest);
                                    }
                                    File.Move(tmp, dest);
                                    File.SetLastWriteTimeUtc(dest, new DateTime(inArrivo.Tempo, DateTimeKind.Utc));
                                    prossimo();
                                }
                            }
                            break;
                        case "NOFILE":
                            /* file sparito sulla regia: si va avanti */
                            prossimo();
                            break;
                        default:
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Dire("Errore: " + ex.Message, false);
            }
            finally
            {
                if (fs != null)
                {
                    fs.Dispose();
                }
            }
        }
    }

    /* ====================================================================== TRASMETTITORE */

    internal sealed class Remoto
    {
        public string Id;
        public string Ip;
        public int Porta;
        public string Nome = "";
        public string Codice = "";
        /* trovato | collegamento | file | pronto | errore | scollegato */
        public string Stato = "trovato";
        public string Nota = "";
        public bool Voluto;
        public bool Pronto;
        public Canale Canale;
        public int Giro;
        public string Seq = "";
        /* video in partenza: una coda per receiver, cosi' uno lento non frena gli altri */
        public readonly Queue<KeyValuePair<byte, byte[]>> Coda = new Queue<KeyValuePair<byte, byte[]>>();
        public long CodaByte;
        public bool VuoleTesta = true;
        /* receiver senza audio (lo decide la regia) */
        public bool Muto;
    }

    internal sealed class Trasmettitore
    {
        private readonly string nome;
        private readonly Dictionary<string, Remoto> remoti = new Dictionary<string, Remoto>();
        private readonly object blocco = new object();
        private int seq;
        private volatile bool fermo;

        /* elenco dei file da tenere allineati sui ricevitori */
        public Func<List<VoceFile>> Manifesto;
        /* qualcosa e' cambiato nell'elenco: la regia lo ridisegna */
        public event Action Cambiato;
        /* messaggio dalla pagina di uscita di un ricevitore (id, JSON) */
        public event Action<string, string> Su;

        public Trasmettitore(string nome)
        {
            this.nome = Rete.Pulisci(nome);
        }

        public List<Remoto> Elenco()
        {
            lock (blocco)
            {
                return remoti.Values.OrderBy(r => r.Nome).ThenBy(r => r.Ip).ToList();
            }
        }

        private void Avvisa()
        {
            Action c = Cambiato;
            if (c != null)
            {
                c();
            }
        }

        private Remoto Trova(string ip, int porta, bool crea)
        {
            string id = ip + ":" + porta;
            lock (blocco)
            {
                Remoto r;
                if (!remoti.TryGetValue(id, out r) && crea)
                {
                    r = new Remoto { Id = id, Ip = ip, Porta = porta };
                    remoti[id] = r;
                }
                return r;
            }
        }

        /* ricerca dei ricevitori nella stessa rete: domanda in broadcast su tutte le schede e le porte note */
        public void Cerca()
        {
            new Thread(() =>
            {
                try
                {
                    byte[] dom = Encoding.UTF8.GetBytes(Rete.Protocollo + "?");
                    var prese = new List<UdpClient>();
                    var da = new List<IPAddress>(Rete.Indirizzi());
                    da.Add(IPAddress.Loopback);
                    foreach (IPAddress mio in da)
                    {
                        try
                        {
                            var u = new UdpClient(new IPEndPoint(mio, 0));
                            u.EnableBroadcast = true;
                            foreach (int p in Rete.Porte)
                            {
                                u.Send(dom, dom.Length, new IPEndPoint(IPAddress.Loopback.Equals(mio) ? IPAddress.Loopback : IPAddress.Broadcast, p));
                            }
                            prese.Add(u);
                        }
                        catch
                        {
                        }
                    }
                    int fine = Environment.TickCount + 1500;
                    while (unchecked(fine - Environment.TickCount) > 0)
                    {
                        foreach (UdpClient u in prese)
                        {
                            try
                            {
                                while (u.Available > 0)
                                {
                                    var chi = new IPEndPoint(IPAddress.Any, 0);
                                    string[] r = Encoding.UTF8.GetString(u.Receive(ref chi)).Split('\t');
                                    int porta;
                                    if (r.Length >= 3 && r[0] == Rete.Protocollo + "!" && int.TryParse(r[2], out porta))
                                    {
                                        /* ricevitore su questo stesso computer: un solo nome, quello locale */
                                        string ip = da.Contains(chi.Address) ? "127.0.0.1" : chi.Address.ToString();
                                        Remoto x = Trova(ip, porta, true);
                                        x.Nome = r[1];
                                    }
                                }
                            }
                            catch
                            {
                            }
                        }
                        Thread.Sleep(60);
                    }
                    foreach (UdpClient u in prese)
                    {
                        u.Close();
                    }
                }
                catch
                {
                }
                Avvisa();
            }) { IsBackground = true, Name = "qpd-cerca" }.Start();
        }

        /* collega (e tiene collegato) un ricevitore; porta 0 = prova le porte note */
        public void Collega(string ip, int porta, string codice, bool muto = false)
        {
            ip = (ip ?? "").Trim();
            if (ip.Length == 0)
            {
                return;
            }
            if (porta <= 0)
            {
                Remoto gia = Elenco().FirstOrDefault(x => x.Ip == ip);
                porta = gia != null ? gia.Porta : 0;
            }
            Remoto r = Trova(ip, porta <= 0 ? Rete.Porte[0] : porta, true);
            r.Codice = (codice ?? "").Trim();
            r.Muto = muto;
            r.Voluto = true;
            r.Nota = "";
            int giro = ++r.Giro;
            bool prova = porta <= 0;
            if (r.Canale != null)
            {
                r.Canale.Dispose();
            }
            new Thread(() => Tieni(r, giro, prova)) { IsBackground = true, Name = "qpd-remoto" }.Start();
        }

        public void Scollega(string id, bool dimentica)
        {
            Remoto r;
            lock (blocco)
            {
                if (!remoti.TryGetValue(id, out r))
                {
                    return;
                }
                if (dimentica)
                {
                    remoti.Remove(id);
                }
            }
            r.Voluto = false;
            r.Giro++;
            r.Pronto = false;
            r.Stato = "scollegato";
            r.Nota = "";
            if (r.Canale != null)
            {
                r.Canale.Dispose();
            }
            Avvisa();
        }

        public void Ferma()
        {
            fermo = true;
            foreach (Remoto r in Elenco())
            {
                r.Voluto = false;
                if (r.Canale != null)
                {
                    r.Canale.Dispose();
                }
            }
        }

        /* comando per le uscite remote pronte */
        public void Invia(string json)
        {
            foreach (Remoto r in Elenco())
            {
                if (r.Pronto && r.Canale != null)
                {
                    r.Canale.Testo("M\t" + json);
                }
            }
        }

        public void InviaA(string id, string json)
        {
            Remoto r = Elenco().FirstOrDefault(x => x.Id == id);
            if (r != null && r.Canale != null && !r.Canale.Chiuso)
            {
                r.Canale.Testo("M\t" + json);
            }
        }

        public bool QualcunoPronto()
        {
            return Elenco().Any(r => r.Pronto);
        }

        /* massimo di video in attesa per un receiver: oltre, si butta e si riparte dal frammento nuovo */
        private const long CodaMax = 6 * 1024 * 1024;

        /* un frammento del flusso (inizia sempre con un fotogramma chiave) per tutti i receiver pronti */
        public void MandaVideo(byte[] testa, bool conAudio, byte[] frammento, bool chiave)
        {
            foreach (Remoto r in Elenco())
            {
                if (!r.Pronto)
                {
                    continue;
                }
                lock (r.Coda)
                {
                    /* chi deve (ri)partire aspetta un pezzo che inizia con un fotogramma chiave */
                    if (r.VuoleTesta && !chiave && r.CodaByte <= CodaMax)
                    {
                        continue;
                    }
                    if (r.CodaByte > CodaMax)
                    {
                        r.Coda.Clear();
                        r.CodaByte = 0;
                        r.VuoleTesta = true;
                        if (!chiave)
                        {
                            continue;
                        }
                    }
                    if (r.VuoleTesta)
                    {
                        r.VuoleTesta = false;
                        r.Coda.Enqueue(new KeyValuePair<byte, byte[]>((byte)(conAudio ? 'I' : 'i'), testa));
                        r.CodaByte += testa.Length;
                    }
                    r.Coda.Enqueue(new KeyValuePair<byte, byte[]>((byte)'V', frammento));
                    r.CodaByte += frammento.Length;
                    Monitor.Pulse(r.Coda);
                }
            }
        }

        /* audio acceso o spento su un receiver */
        public void Muta(string id, bool muto)
        {
            Remoto r = Elenco().FirstOrDefault(x => x.Id == id);
            if (r == null)
            {
                return;
            }
            r.Muto = muto;
            DiMuto(r);
            Avvisa();
        }

        private static void DiMuto(Remoto r)
        {
            Canale c = r.Canale;
            if (c != null && !c.Chiuso)
            {
                c.Testo("M\t{\"mon\":\"mute\",\"on\":" + (r.Muto ? "true" : "false") + "}");
            }
        }

        /* flusso ripartito (nuova intestazione): tutti i receiver ricominciano da li' */
        public void NuovoFlusso()
        {
            foreach (Remoto r in Elenco())
            {
                lock (r.Coda)
                {
                    r.Coda.Clear();
                    r.CodaByte = 0;
                    r.VuoleTesta = true;
                }
            }
        }

        private void GiroVideo(Remoto r, Canale c)
        {
            while (!c.Chiuso)
            {
                KeyValuePair<byte, byte[]> x;
                lock (r.Coda)
                {
                    if (r.Coda.Count == 0)
                    {
                        Monitor.Wait(r.Coda, 500);
                        continue;
                    }
                    x = r.Coda.Dequeue();
                    r.CodaByte -= x.Value.Length;
                }
                if (!c.Invia(x.Key, x.Value, -1))
                {
                    return;
                }
            }
        }

        /* i file sono cambiati (nuova cartella, file aggiunti): tutti i ricevitori si riallineano */
        public void Riallinea()
        {
            foreach (Remoto r in Elenco())
            {
                if (r.Canale != null && !r.Canale.Chiuso && r.Stato != "collegamento")
                {
                    MandaManifesto(r);
                }
            }
        }

        private Dictionary<string, VoceFile> MandaManifesto(Remoto r)
        {
            var mappa = new Dictionary<string, VoceFile>(StringComparer.OrdinalIgnoreCase);
            var sb = new StringBuilder();
            r.Seq = Interlocked.Increment(ref seq).ToString();
            sb.Append("MAN\t").Append(r.Seq);
            List<VoceFile> l = Manifesto != null ? Manifesto() : new List<VoceFile>();
            foreach (VoceFile f in l)
            {
                if (f.Rel != Rete.VoceApp && !Rete.Sicuro(f.Rel))
                {
                    continue;
                }
                mappa[f.Rel] = f;
                sb.Append('\n').Append(f.Rel).Append('\t').Append(f.Dim).Append('\t').Append(f.Tempo);
            }
            r.Pronto = false;
            r.Stato = "file";
            r.Nota = "";
            lock (blocco)
            {
                manifesti[r.Id] = mappa;
            }
            r.Canale.Testo(sb.ToString());
            Avvisa();
            return mappa;
        }

        private readonly Dictionary<string, Dictionary<string, VoceFile>> manifesti = new Dictionary<string, Dictionary<string, VoceFile>>();

        private void Tieni(Remoto r, int giro, bool provaPorte)
        {
            bool primo = true;
            while (!fermo && r.Voluto && r.Giro == giro)
            {
                r.Stato = "collegamento";
                r.Pronto = false;
                Avvisa();
                TcpClient t = null;
                int[] porte = provaPorte && primo ? Rete.Porte : new[] { r.Porta };
                foreach (int p in porte)
                {
                    try
                    {
                        var c = new TcpClient();
                        IAsyncResult ar = c.BeginConnect(r.Ip, p, null, null);
                        if (ar.AsyncWaitHandle.WaitOne(2500) && c.Connected)
                        {
                            c.EndConnect(ar);
                            t = c;
                            if (p != r.Porta)
                            {
                                /* trovato su un'altra porta nota: l'identita' segue la porta giusta */
                                lock (blocco)
                                {
                                    remoti.Remove(r.Id);
                                    r.Porta = p;
                                    r.Id = r.Ip + ":" + p;
                                    remoti[r.Id] = r;
                                }
                            }
                            break;
                        }
                        c.Close();
                    }
                    catch
                    {
                    }
                }
                if (t == null)
                {
                    r.Stato = "errore";
                    r.Nota = "non raggiungibile (ricevitore spento, IP sbagliato o firewall)";
                    Avvisa();
                    primo = false;
                    Aspetta(r, giro, 3000);
                    continue;
                }
                primo = false;
                var can = new Canale(t);
                r.Canale = can;
                bool rifiutato = Parla(r, can);
                can.Dispose();
                r.Pronto = false;
                if (r.Giro != giro)
                {
                    return;
                }
                if (rifiutato)
                {
                    r.Voluto = false;
                    r.Stato = "errore";
                    Avvisa();
                    return;
                }
                r.Stato = "errore";
                r.Nota = "collegamento caduto · riprovo";
                Avvisa();
                Aspetta(r, giro, 2000);
            }
        }

        private void Aspetta(Remoto r, int giro, int ms)
        {
            int fine = Environment.TickCount + ms;
            while (!fermo && r.Voluto && r.Giro == giro && unchecked(fine - Environment.TickCount) > 0)
            {
                Thread.Sleep(100);
            }
        }

        /* true = il ricevitore ha rifiutato (codice o versione): inutile riprovare da soli */
        private bool Parla(Remoto r, Canale c)
        {
            byte tipo;
            byte[] dati;
            c.Testo("HELLO\t" + r.Codice + "\t" + nome + "\t" + Rete.Protocollo);
            if (!c.Leggi(out tipo, out dati) || tipo != 'T')
            {
                return false;
            }
            string[] h = Encoding.UTF8.GetString(dati).Split('\t');
            if (h[0] == "NO")
            {
                r.Nota = h.Length > 1 ? h[1] : "rifiutato";
                return true;
            }
            if (h[0] != "OK")
            {
                r.Nota = "risposta non valida: su quella porta non c'e' un ricevitore";
                return true;
            }
            if (h.Length > 1)
            {
                r.Nome = h[1];
            }
            var hb = new Timer(_ =>
            {
                c.Testo("HB");
                if (unchecked(Environment.TickCount - c.UltimoArrivo) > 12000)
                {
                    c.Dispose();
                }
            }, null, 2000, 2000);
            lock (r.Coda)
            {
                r.Coda.Clear();
                r.CodaByte = 0;
                r.VuoleTesta = true;
            }
            new Thread(() => GiroVideo(r, c)) { IsBackground = true, Name = "qpd-video" }.Start();
            try
            {
                MandaManifesto(r);
                var blocchi = new byte[Rete.Blocco];
                while (c.Leggi(out tipo, out dati))
                {
                    if (tipo != 'T')
                    {
                        continue;
                    }
                    string t = Encoding.UTF8.GetString(dati);
                    int tab = t.IndexOf('\t');
                    string cmd = tab < 0 ? t : t.Substring(0, tab);
                    string arg = tab < 0 ? "" : t.Substring(tab + 1);
                    switch (cmd)
                    {
                        case "HB":
                            break;
                        case "GET":
                            {
                                Dictionary<string, VoceFile> m;
                                VoceFile f = null;
                                lock (blocco)
                                {
                                    if (manifesti.TryGetValue(r.Id, out m))
                                    {
                                        m.TryGetValue(arg, out f);
                                    }
                                }
                                /* si serve solo cio' che e' nell'elenco appena mandato */
                                if (f == null || !File.Exists(f.Percorso))
                                {
                                    c.Testo("NOFILE\t" + arg);
                                    break;
                                }
                                try
                                {
                                    using (var fs = new FileStream(f.Percorso, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, Rete.Blocco))
                                    {
                                        long dim = fs.Length;
                                        c.Testo("FILE\t" + arg + "\t" + dim);
                                        long fatto = 0;
                                        while (fatto < dim)
                                        {
                                            int n = fs.Read(blocchi, 0, (int)Math.Min(Rete.Blocco, dim - fatto));
                                            if (n <= 0)
                                            {
                                                /* file accorciato durante l'invio: si completa con zeri, la prossima volta si riallinea */
                                                n = (int)Math.Min(Rete.Blocco, dim - fatto);
                                                Array.Clear(blocchi, 0, n);
                                            }
                                            if (!c.Invia((byte)'D', blocchi, n))
                                            {
                                                return false;
                                            }
                                            fatto += n;
                                        }
                                    }
                                }
                                catch (IOException)
                                {
                                    c.Testo("NOFILE\t" + arg);
                                }
                            }
                            break;
                        case "PROG":
                            {
                                string[] p = arg.Split('\t');
                                if (p.Length >= 2)
                                {
                                    r.Nota = "file " + (int.Parse(p[0]) + 1) + " di " + p[1];
                                    Avvisa();
                                }
                            }
                            break;
                        case "SYNCED":
                            if (arg == r.Seq)
                            {
                                r.Pronto = true;
                                r.Stato = "pronto";
                                r.Nota = "";
                                DiMuto(r);
                                Avvisa();
                            }
                            break;
                        case "UP":
                            {
                                Action<string, string> e = Su;
                                if (e != null)
                                {
                                    e(r.Id, arg);
                                }
                            }
                            break;
                        default:
                            break;
                    }
                }
            }
            catch
            {
            }
            finally
            {
                hb.Dispose();
            }
            return false;
        }
    }

    /* divide il flusso MP4 a frammenti prodotto da ffmpeg: l'intestazione (ftyp + moov) e poi
       un frammento alla volta (moof + mdat), ognuno riproducibile da solo */
    internal sealed class TagliaMp4
    {
        private byte[] buf = new byte[1 << 20];
        private int pieno;
        private readonly MemoryStream testa = new MemoryStream();
        private readonly MemoryStream fram = new MemoryStream();
        private bool testaFatta;

        public event Action<byte[]> Testa;
        /* frammento e se inizia con un fotogramma chiave del video (da li' un receiver puo' partire) */
        public event Action<byte[], bool> Frammento;
        private bool chiave;

        /* scorre le scatole figlie fra da e fine */
        private static IEnumerable<KeyValuePair<string, int[]>> Scatole(byte[] b, int da, int fine)
        {
            while (da + 8 <= fine)
            {
                int n = (b[da] << 24) | (b[da + 1] << 16) | (b[da + 2] << 8) | b[da + 3];
                if (n < 8 || da + n > fine)
                {
                    yield break;
                }
                yield return new KeyValuePair<string, int[]>(Encoding.ASCII.GetString(b, da + 4, 4), new[] { da + 8, da + n });
                da += n;
            }
        }

        private static uint U32(byte[] b, int p)
        {
            return ((uint)b[p] << 24) | ((uint)b[p + 1] << 16) | ((uint)b[p + 2] << 8) | b[p + 3];
        }

        /* moof: la traccia 1 (video) e' presente e il suo primo campione e' un fotogramma chiave? */
        private static bool MoofChiave(byte[] b, int da, int fine)
        {
            foreach (var traf in Scatole(b, da, fine))
            {
                if (traf.Key != "traf")
                {
                    continue;
                }
                uint traccia = 0;
                uint predef = 0x10000;
                uint primo = 0;
                bool haPrimo = false;
                bool haCampioni = false;
                foreach (var x in Scatole(b, traf.Value[0], traf.Value[1]))
                {
                    int p = x.Value[0];
                    if (x.Key == "tfhd")
                    {
                        uint fl = U32(b, p) & 0xffffff;
                        traccia = U32(b, p + 4);
                        p += 8;
                        if ((fl & 0x1) != 0) p += 8;
                        if ((fl & 0x2) != 0) p += 4;
                        if ((fl & 0x8) != 0) p += 4;
                        if ((fl & 0x10) != 0) p += 4;
                        if ((fl & 0x20) != 0) predef = U32(b, p);
                    }
                    else if (x.Key == "trun" && !haCampioni)
                    {
                        uint fl = U32(b, p) & 0xffffff;
                        haCampioni = U32(b, p + 4) > 0;
                        p += 8;
                        if ((fl & 0x1) != 0) p += 4;
                        if ((fl & 0x4) != 0)
                        {
                            primo = U32(b, p);
                            haPrimo = true;
                        }
                        else if ((fl & 0x400) != 0)
                        {
                            if ((fl & 0x100) != 0) p += 4;
                            if ((fl & 0x200) != 0) p += 4;
                            primo = U32(b, p);
                            haPrimo = true;
                        }
                    }
                }
                if (traccia == 1 && haCampioni)
                {
                    return ((haPrimo ? primo : predef) & 0x10000) == 0;
                }
            }
            return false;
        }

        public void Dai(byte[] dati, int n)
        {
            if (pieno + n > buf.Length)
            {
                Array.Resize(ref buf, Math.Max(buf.Length * 2, pieno + n));
            }
            Buffer.BlockCopy(dati, 0, buf, pieno, n);
            pieno += n;
            int pos = 0;
            while (pieno - pos >= 8)
            {
                long dim = ((long)buf[pos] << 24) | ((long)buf[pos + 1] << 16) | ((long)buf[pos + 2] << 8) | buf[pos + 3];
                if (dim < 8 || dim > 256 * 1024 * 1024)
                {
                    /* non e' un flusso MP4 valido: si scarta tutto */
                    pieno = 0;
                    return;
                }
                if (pieno - pos < dim)
                {
                    break;
                }
                string tipo = Encoding.ASCII.GetString(buf, pos + 4, 4);
                if (!testaFatta)
                {
                    if (tipo == "moof")
                    {
                        testaFatta = true;
                        Action<byte[]> t = Testa;
                        if (t != null)
                        {
                            t(testa.ToArray());
                        }
                    }
                    else
                    {
                        testa.Write(buf, pos, (int)dim);
                    }
                }
                if (testaFatta && (tipo == "moof" || tipo == "mdat"))
                {
                    if (tipo == "moof")
                    {
                        chiave = MoofChiave(buf, pos + 8, pos + (int)dim);
                    }
                    fram.Write(buf, pos, (int)dim);
                    if (tipo == "mdat")
                    {
                        Action<byte[], bool> f = Frammento;
                        if (f != null)
                        {
                            f(fram.ToArray(), chiave);
                        }
                        fram.SetLength(0);
                    }
                }
                pos += (int)dim;
            }
            if (pos > 0)
            {
                Buffer.BlockCopy(buf, pos, buf, 0, pieno - pos);
                pieno -= pos;
            }
        }
    }
}
