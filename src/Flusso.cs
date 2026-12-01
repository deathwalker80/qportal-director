using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using NAudio.Wave;

namespace QPortalDirector
{
    /* trasmissione ai Q-Portal Receiver: la finestra di uscita catturata e compressa da ffmpeg (H.264 + AAC,
       MP4 a frammenti di mezzo secondo), letta da qui e inoltrata sui collegamenti gia' aperti */
    internal sealed partial class Director
    {
        private Process flussoFf;
        private AudioFlusso flussoAudio;
        private int flussoGiro;
        private int qualita = 6;
        private bool flussoGdi;
        /* compressore del video: nvenc (NVIDIA), qsv (Intel), amf (AMD) oppure x264 (processore); null = da provare */
        private string flussoEnc;
        private bool flussoProva;
        private bool flussoRotto;
        private bool flussoAvvisato;
        private DateTime flussoDa;
        private readonly StringBuilder flussoLog = new StringBuilder();

        /* la trasmissione gira solo quando serve: almeno un receiver collegato e l'uscita aperta */
        private void AggiornaFlusso()
        {
            if (tx == null || chiusura)
            {
                return;
            }
            bool serve = tx.QualcunoPronto() && uscitaPronta && uscita.Visible;
            if (!serve)
            {
                flussoRotto = false;
                if (flussoFf != null)
                {
                    FermaFlusso();
                    StatoRemoti();
                }
                return;
            }
            if (flussoFf == null && !flussoRotto)
            {
                AvviaFlusso();
                StatoRemoti();
            }
        }

        private void AvviaFlusso()
        {
            string ffmpeg = TrovaFfmpeg(progetto);
            if (ffmpeg == null)
            {
                flussoRotto = true;
                if (!flussoAvvisato)
                {
                    flussoAvvisato = true;
                    Avviso("Monitor di rete: manca ffmpeg.exe, va messo nella stessa cartella di QPortalDirector.exe", true);
                }
                return;
            }
            if (flussoEnc == null)
            {
                /* prima volta: si prova quale scheda video sa comprimere, poi si riparte */
                if (!flussoProva)
                {
                    flussoProva = true;
                    new Thread(() =>
                    {
                        string scelto = ProvaCompressori(ffmpeg);
                        DallaRete(() =>
                        {
                            flussoEnc = scelto;
                            flussoProva = false;
                            AggiornaFlusso();
                        });
                    }) { IsBackground = true, Name = "qpd-prova" }.Start();
                }
                return;
            }

            /* misura della trasmissione: quella dell'uscita, al massimo Full HD, sempre pari */
            Rectangle r = uscita.RectangleToScreen(uscita.ClientRectangle);
            /* area visibile (taratura dello schermo): si trasmette solo quella, senza i margini neri */
            Rectangle vis = uscita.AreaVisibile(r.Width, r.Height);
            bool ritaglio = vis.Width < r.Width || vis.Height < r.Height;
            double k = Math.Min(1.0, Math.Min(1920.0 / Math.Max(1, vis.Width), 1080.0 / Math.Max(1, vis.Height)));
            /* w x h = finestra intera in scala; cw x ch = la parte trasmessa */
            int w = Math.Max(320, (int)(r.Width * k) / 2 * 2);
            int h = Math.Max(180, (int)(r.Height * k) / 2 * 2);
            int cw = ritaglio ? Math.Min(w, Math.Max(64, (int)(vis.Width * k) / 2 * 2)) : w;
            int ch = ritaglio ? Math.Min(h, Math.Max(64, (int)(vis.Height * k) / 2 * 2)) : h;
            int cx = Math.Max(0, Math.Min(w - cw, (int)Math.Round(vis.X * k)));
            int cy = Math.Max(0, Math.Min(h - ch, (int)Math.Round(vis.Y * k)));

            int giro = ++flussoGiro;
            flussoLog.Clear();
            flussoDa = DateTime.UtcNow;

            AudioFlusso audio = null;
            try
            {
                audio = new AudioFlusso("qpd_audio_" + Process.GetCurrentProcess().Id + "_" + giro);
            }
            catch
            {
                audio = null;
            }
            flussoAudio = audio;

            string sorgente = flussoGdi
                ? "-f gdigrab -framerate 30 -draw_mouse 0 -offset_x " + (r.X + vis.X) + " -offset_y " + (r.Y + vis.Y) + " -video_size " + (vis.Width / 2 * 2) + "x" + (vis.Height / 2 * 2) + " -i desktop"
                : "-f lavfi -i \"gfxcapture=hwnd=" + uscita.Handle.ToInt64() + ":capture_cursor=0:display_border=0:max_framerate=30:width=" + w + ":height=" + h +
                  ":resize_mode=scale_aspect,hwdownload,format=bgra\"";
            string arg = "-hide_banner -loglevel warning -thread_queue_size 64 " + sorgente +
                (audio != null ? " -thread_queue_size 64 -f s16le -ar " + audio.Frequenza + " -ac " + audio.Canali + " -i \\\\.\\pipe\\" + audio.Nome : "") +
                (flussoGdi ? " -vf scale=" + cw + ":" + ch : (ritaglio ? " -vf crop=" + cw + ":" + ch + ":" + cx + ":" + cy : "")) +
                " -r 30 " + ArgCompressore(flussoEnc, qualita) +
                (audio != null ? " -c:a aac -b:a 160k -ac 2" : "") +
                " -f mp4 -movflags frag_every_frame+empty_moov+default_base_moof pipe:1";
            try
            {
                var psi = new ProcessStartInfo(ffmpeg, arg)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.EnvironmentVariables["__COMPAT_LAYER"] = "HighDpiAware";
                var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                p.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data != null)
                    {
                        lock (flussoLog)
                        {
                            if (flussoLog.Length < 20000)
                            {
                                flussoLog.AppendLine(e.Data);
                            }
                        }
                    }
                };
                p.Exited += (s, e) => DallaRete(() => FlussoUscito(p, giro));
                p.Start();
                p.BeginErrorReadLine();
                flussoFf = p;
                tx.NuovoFlusso();
                bool conAudio = audio != null;
                new Thread(() => LeggiFlusso(p, giro, conAudio)) { IsBackground = true, Name = "qpd-flusso" }.Start();
            }
            catch (Exception ex)
            {
                flussoRotto = true;
                FermaFlusso();
                Avviso("Monitor di rete: trasmissione non avviata: " + ex.Message, true);
            }
        }

        private void LeggiFlusso(Process p, int giro, bool conAudio)
        {
            byte[] testa = null;
            var taglio = new TagliaMp4();
            taglio.Testa += t => testa = t;
            /* un pezzo per fotogramma: si spediscono a gruppi di tre (circa 40 ms), e un fotogramma chiave apre sempre un gruppo */
            var gruppo = new MemoryStream();
            int nel = 0;
            bool gruppoChiave = false;
            Action spedisci = () =>
            {
                if (nel > 0 && testa != null && giro == flussoGiro)
                {
                    tx.MandaVideo(testa, conAudio, gruppo.ToArray(), gruppoChiave);
                }
                gruppo.SetLength(0);
                nel = 0;
                gruppoChiave = false;
            };
            taglio.Frammento += (f, chiave) =>
            {
                if (chiave)
                {
                    spedisci();
                    gruppoChiave = true;
                }
                gruppo.Write(f, 0, f.Length);
                nel++;
                if (nel >= 3)
                {
                    spedisci();
                }
            };
            var buf = new byte[256 * 1024];
            try
            {
                Stream st = p.StandardOutput.BaseStream;
                int n;
                while ((n = st.Read(buf, 0, buf.Length)) > 0)
                {
                    taglio.Dai(buf, n);
                }
            }
            catch
            {
            }
        }

        /* ffmpeg uscito da solo: prima si riprova con la cattura classica dello schermo, poi ci si ferma */
        private void FlussoUscito(Process p, int giro)
        {
            if (flussoFf != p || giro != flussoGiro)
            {
                return;
            }
            string perche;
            lock (flussoLog)
            {
                string[] righe = flussoLog.ToString().Trim().Split('\n');
                perche = righe.Length > 0 ? righe[righe.Length - 1].Trim() : "";
            }
            bool subito = (DateTime.UtcNow - flussoDa).TotalSeconds < 8;
            FermaFlusso();
            if (subito && flussoEnc != "x264")
            {
                /* la scheda video non ce l'ha fatta: si comprime col processore */
                flussoEnc = "x264";
                AggiornaFlusso();
                StatoRemoti();
                return;
            }
            if (subito && !flussoGdi)
            {
                flussoGdi = true;
                Avviso("Monitor di rete: cattura della finestra non disponibile su questo Windows, uso la cattura dello schermo (l'uscita non deve essere coperta)", true);
                AggiornaFlusso();
                return;
            }
            if (subito)
            {
                flussoRotto = true;
                Avviso("Monitor di rete: trasmissione interrotta: " + perche, true);
            }
            else
            {
                AggiornaFlusso();
            }
            StatoRemoti();
        }

        /* argomenti di ffmpeg per il compressore scelto: ritardo minimo, un fotogramma chiave al secondo */
        private static string ArgCompressore(string enc, int mbit)
        {
            string banda = " -b:v " + mbit + "M -maxrate " + mbit + "M -bufsize " + Math.Max(1, mbit / 2) + "M -g 30";
            switch (enc)
            {
                case "nvenc":
                    return "-c:v h264_nvenc -preset p4 -tune ull -rc cbr -bf 0 -no-scenecut 1 -profile:v high -pix_fmt yuv420p" + banda;
                case "qsv":
                    return "-c:v h264_qsv -preset veryfast -async_depth 1 -look_ahead 0 -bf 0 -profile:v high -pix_fmt nv12" + banda;
                case "amf":
                    return "-c:v h264_amf -usage ultralowlatency -quality speed -rc cbr -bf 0 -profile:v high -pix_fmt nv12" + banda;
                default:
                    return "-c:v libx264 -preset veryfast -tune zerolatency -profile:v high -pix_fmt yuv420p -keyint_min 30 -sc_threshold 0" + banda;
            }
        }

        /* prova i compressori delle schede video con un filmato finto di pochi fotogrammi: il primo che riesce vince */
        private static string ProvaCompressori(string ffmpeg)
        {
            foreach (string enc in new[] { "nvenc", "qsv", "amf" })
            {
                try
                {
                    var psi = new ProcessStartInfo(ffmpeg,
                        "-hide_banner -loglevel error -f lavfi -i color=c=black:s=1280x720:r=30 -frames:v 10 " + ArgCompressore(enc, 6) + " -f null -")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using (Process p = Process.Start(psi))
                    {
                        if (p.WaitForExit(8000))
                        {
                            if (p.ExitCode == 0)
                            {
                                return enc;
                            }
                        }
                        else
                        {
                            p.Kill();
                        }
                    }
                }
                catch
                {
                }
            }
            return "x264";
        }

        private string NomeCompressore()
        {
            switch (flussoEnc)
            {
                case "nvenc":
                    return "scheda video NVIDIA";
                case "qsv":
                    return "scheda video Intel";
                case "amf":
                    return "scheda video AMD";
                case "x264":
                    return "processore";
                default:
                    return "";
            }
        }

        private void FermaFlusso()
        {
            flussoGiro++;
            Process p = flussoFf;
            flussoFf = null;
            if (p != null)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill();
                    }
                }
                catch
                {
                }
            }
            AudioFlusso a = flussoAudio;
            flussoAudio = null;
            if (a != null)
            {
                a.Chiudi();
            }
        }
    }

    /* audio del computer consegnato a ffmpeg attraverso una pipe, a ritmo d'orologio:
       quando Windows non consegna nulla (silenzio) si mandano zeri, cosi' il flusso non si ferma mai */
    internal sealed class AudioFlusso
    {
        public readonly string Nome;
        public readonly int Frequenza;
        public readonly int Canali;

        private readonly WasapiLoopbackCapture cattura;
        private readonly NamedPipeServerStream pipe;
        private readonly ConcurrentQueue<byte[]> coda = new ConcurrentQueue<byte[]>();
        private readonly bool virgola;
        private long inCoda;
        private volatile bool chiuso;

        public AudioFlusso(string nome)
        {
            Nome = nome;
            cattura = new WasapiLoopbackCapture();
            WaveFormat f = cattura.WaveFormat;
            if (f.BitsPerSample != 16 && f.BitsPerSample != 32)
            {
                cattura.Dispose();
                throw new Exception("formato audio non gestito");
            }
            Frequenza = f.SampleRate;
            Canali = f.Channels;
            virgola = f.BitsPerSample == 32;
            pipe = new NamedPipeServerStream(nome, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 1 << 18);
            cattura.DataAvailable += Arrivo;
            cattura.StartRecording();
            new Thread(Giro) { IsBackground = true, Name = "qpd-audio" }.Start();
        }

        private void Arrivo(object s, WaveInEventArgs e)
        {
            if (chiuso || e.BytesRecorded == 0)
            {
                return;
            }
            byte[] b;
            if (!virgola)
            {
                b = new byte[e.BytesRecorded];
                Buffer.BlockCopy(e.Buffer, 0, b, 0, e.BytesRecorded);
            }
            else
            {
                int campioni = e.BytesRecorded / 4;
                b = new byte[campioni * 2];
                for (int i = 0; i < campioni; i++)
                {
                    float v = BitConverter.ToSingle(e.Buffer, i * 4);
                    v = v > 1f ? 1f : (v < -1f ? -1f : v);
                    short c = (short)(v * 32767f);
                    b[i * 2] = (byte)c;
                    b[i * 2 + 1] = (byte)(c >> 8);
                }
            }
            /* mai piu' di mezzo secondo in attesa: l'audio resta "dal vivo" */
            if (Interlocked.Read(ref inCoda) > Frequenza * Canali)
            {
                return;
            }
            coda.Enqueue(b);
            Interlocked.Add(ref inCoda, b.Length);
        }

        private void Giro()
        {
            try
            {
                pipe.WaitForConnection();
                var ora = Stopwatch.StartNew();
                long scritti = 0;
                int blocco = Canali * 2;
                byte[] avanzo = null;
                int avanzoPos = 0;
                while (!chiuso)
                {
                    long dovuti = (long)(ora.Elapsed.TotalSeconds * Frequenza) * blocco;
                    long manca = dovuti - scritti;
                    if (manca < blocco * 128)
                    {
                        Thread.Sleep(5);
                        continue;
                    }
                    var fuori = new byte[manca];
                    int pos = 0;
                    while (pos < fuori.Length)
                    {
                        if (avanzo == null)
                        {
                            if (!coda.TryDequeue(out avanzo))
                            {
                                avanzo = null;
                                break;
                            }
                            Interlocked.Add(ref inCoda, -avanzo.Length);
                            avanzoPos = 0;
                        }
                        int n = Math.Min(fuori.Length - pos, avanzo.Length - avanzoPos);
                        Buffer.BlockCopy(avanzo, avanzoPos, fuori, pos, n);
                        pos += n;
                        avanzoPos += n;
                        if (avanzoPos >= avanzo.Length)
                        {
                            avanzo = null;
                        }
                    }
                    /* il resto di "fuori" e' gia' a zero: silenzio */
                    pipe.Write(fuori, 0, fuori.Length);
                    scritti += fuori.Length;
                }
            }
            catch
            {
            }
        }

        public void Chiudi()
        {
            chiuso = true;
            try
            {
                cattura.StopRecording();
            }
            catch
            {
            }
            try
            {
                cattura.Dispose();
            }
            catch
            {
            }
            try
            {
                pipe.Dispose();
            }
            catch
            {
            }
        }
    }
}
