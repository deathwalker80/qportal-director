using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using NAudio.Wave;

namespace QPortalDirector
{
    /* registrazione di cio' che va in onda: lo schermo dell'uscita (ffmpeg) + l'audio del computer (WASAPI),
       uniti in un MP4 nella cartella Registrazioni della presentazione */
    internal sealed partial class Director
    {
        private const string CartellaRec = "Registrazioni";

        private Process recFf;
        private AudioRec recAudio;
        private Stopwatch recOra;
        private double recInizioVideo = -1;
        private string recBase;
        private readonly StringBuilder recLog = new StringBuilder();

        private static string TrovaFfmpeg(string progetto)
        {
            var dove = new List<string>
            {
                Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "ffmpeg.exe"),
                Path.Combine(CartellaBin, "ffmpeg.exe")
            };
            if (progetto != null)
            {
                dove.Add(Path.Combine(progetto, "ffmpeg.exe"));
            }
            foreach (string p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                if (p.Trim().Length > 0)
                {
                    try
                    {
                        dove.Add(Path.Combine(p.Trim(), "ffmpeg.exe"));
                    }
                    catch
                    {
                    }
                }
            }
            foreach (string f in dove)
            {
                if (File.Exists(f))
                {
                    return f;
                }
            }
            return null;
        }

        private void StatoRec(bool attiva, string file, string errore)
        {
            AllaRegia(new Dictionary<string, object>
            {
                ["host"] = "rec",
                ["on"] = attiva,
                ["file"] = file ?? "",
                ["err"] = errore ?? ""
            });
        }

        private void AvviaRegistrazione()
        {
            AvviaRegistrazione(flussoGdi);
        }

        /* schermo = cattura classica della zona di schermo (l'uscita non deve essere coperta);
           altrimenti si cattura la finestra di uscita, anche se coperta */
        private void AvviaRegistrazione(bool schermo)
        {
            if (recFf != null)
            {
                return;
            }
            if (progetto == null)
            {
                StatoRec(false, null, "Apri prima la cartella della presentazione: la registrazione si salva li'");
                return;
            }
            if (!uscita.Visible)
            {
                StatoRec(false, null, "Apri prima l'uscita: si registra cio' che si vede sull'uscita");
                return;
            }
            string ffmpeg = TrovaFfmpeg(progetto);
            if (ffmpeg == null)
            {
                StatoRec(false, null, "Manca ffmpeg.exe: va messo nella stessa cartella di QPortalDirector.exe");
                return;
            }

            Rectangle r = uscita.RectangleToScreen(uscita.ClientRectangle);
            int w = r.Width - (r.Width % 2);
            int h = r.Height - (r.Height % 2);
            /* area visibile (taratura dello schermo): si registra solo quella, senza i margini neri */
            Rectangle vis = uscita.AreaVisibile(w, h);
            int vw = vis.Width - (vis.Width % 2);
            int vh = vis.Height - (vis.Height % 2);
            bool ritaglio = vw < w || vh < h;
            if (w < 64 || h < 64 || vw < 64 || vh < 64)
            {
                StatoRec(false, null, "La finestra di uscita e' troppo piccola per registrare");
                return;
            }

            try
            {
                string dir = Path.Combine(progetto, CartellaRec);
                Directory.CreateDirectory(dir);
                recBase = Path.Combine(dir, "Registrazione_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
                recLog.Clear();
                recInizioVideo = -1;
                recOra = Stopwatch.StartNew();

                /* audio: parte per primo, lo scarto col video si toglie al momento dell'unione */
                try
                {
                    recAudio = new AudioRec(recBase + ".audio.wav");
                }
                catch (Exception ex)
                {
                    recAudio = null;
                    Avviso("Registrazione SENZA AUDIO: " + ex.Message, true);
                }

                string sorgente = schermo
                    ? "-f gdigrab -framerate 30 -draw_mouse 0 -offset_x " + (r.X + vis.X) + " -offset_y " + (r.Y + vis.Y) + " -video_size " + vw + "x" + vh + " -i desktop"
                    : "-f lavfi -i \"gfxcapture=hwnd=" + uscita.Handle.ToInt64() + ":capture_cursor=0:display_border=0:max_framerate=30:width=" + w + ":height=" + h +
                      ":resize_mode=scale_aspect,hwdownload,format=bgra\"";
                DateTime partita = DateTime.UtcNow;
                string arg = "-hide_banner -y " + sorgente +
                    (ritaglio && !schermo ? " -vf crop=" + vw + ":" + vh + ":" + vis.X + ":" + vis.Y : "") + " -r 30" +
                    " -c:v libx264 -preset veryfast -crf 20 -pix_fmt yuv420p -g 60 \"" + recBase + ".video.mkv\"";
                var psi = new ProcessStartInfo(ffmpeg, arg)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardError = true
                };
                /* coordinate in pixel reali anche con il ridimensionamento di Windows */
                psi.EnvironmentVariables["__COMPAT_LAYER"] = "HighDpiAware";
                var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                p.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null)
                    {
                        return;
                    }
                    lock (recLog)
                    {
                        if (recInizioVideo < 0 && e.Data.StartsWith("Input #0"))
                        {
                            recInizioVideo = recOra.Elapsed.TotalSeconds;
                        }
                        if (recLog.Length < 20000 && !e.Data.StartsWith("frame="))
                        {
                            recLog.AppendLine(e.Data);
                        }
                    }
                };
                p.Exited += (s, e) => DallaRete(() =>
                {
                    /* ffmpeg uscito da solo: errore (codec mancante, schermo non catturabile...) */
                    if (recFf == p && !schermo && (DateTime.UtcNow - partita).TotalSeconds < 8)
                    {
                        /* la cattura della finestra non e' disponibile su questo Windows: si riparte con quella dello schermo */
                        ChiudiRec(false);
                        try
                        {
                            File.Delete(recBase + ".video.mkv");
                            File.Delete(recBase + ".audio.wav");
                        }
                        catch
                        {
                        }
                        Avviso("Registrazione: cattura della finestra non disponibile, uso la cattura dello schermo (l'uscita non deve essere coperta)", true);
                        AvviaRegistrazione(true);
                        return;
                    }
                    if (recFf == p)
                    {
                        string perche;
                        lock (recLog)
                        {
                            string[] righe = recLog.ToString().Trim().Split('\n');
                            perche = righe.Length > 0 ? righe[righe.Length - 1].Trim() : "";
                        }
                        ChiudiRec(false);
                        StatoRec(false, null, "Registrazione interrotta: " + perche);
                    }
                });
                p.Start();
                p.BeginErrorReadLine();
                recFf = p;
                StatoRec(true, Path.GetFileName(recBase) + ".mp4", null);
            }
            catch (Exception ex)
            {
                ChiudiRec(false);
                StatoRec(false, null, "Registrazione non avviata: " + ex.Message);
            }
        }

        /* ferma video e audio; unisci = produce l'MP4 finale */
        private void ChiudiRec(bool unisci)
        {
            Process p = recFf;
            recFf = null;
            if (p != null)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.StandardInput.Write("q");
                        p.StandardInput.Flush();
                        if (!p.WaitForExit(8000))
                        {
                            p.Kill();
                        }
                    }
                }
                catch
                {
                }
            }
            AudioRec a = recAudio;
            recAudio = null;
            bool conAudio = false;
            if (a != null)
            {
                try
                {
                    a.Chiudi();
                    conAudio = true;
                }
                catch
                {
                }
            }
            if (!unisci || recBase == null)
            {
                return;
            }

            string ffmpeg = TrovaFfmpeg(progetto);
            string video = recBase + ".video.mkv";
            string audio = recBase + ".audio.wav";
            string finale = recBase + ".mp4";
            double scarto = Math.Max(0, recInizioVideo < 0 ? 0 : recInizioVideo);
            new Thread(() =>
            {
                string errore = null;
                try
                {
                    if (!File.Exists(video) || new FileInfo(video).Length < 1000)
                    {
                        throw new Exception("il video non e' stato scritto");
                    }
                    string arg = "-hide_banner -y -i \"" + video + "\"" +
                        (conAudio ? " -ss " + scarto.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + " -i \"" + audio + "\"" : "") +
                        " -c:v copy" + (conAudio ? " -c:a aac -b:a 192k -shortest" : "") + " -movflags +faststart \"" + finale + "\"";
                    var psi = new ProcessStartInfo(ffmpeg, arg) { UseShellExecute = false, CreateNoWindow = true };
                    using (Process m = Process.Start(psi))
                    {
                        m.WaitForExit();
                        if (m.ExitCode != 0 || !File.Exists(finale))
                        {
                            throw new Exception("unione di video e audio non riuscita: restano i file .video.mkv e .audio.wav");
                        }
                    }
                    File.Delete(video);
                    if (conAudio)
                    {
                        File.Delete(audio);
                    }
                }
                catch (Exception ex)
                {
                    errore = ex.Message;
                }
                DallaRete(() =>
                {
                    if (errore != null)
                    {
                        StatoRec(false, null, "Registrazione: " + errore);
                    }
                    else
                    {
                        AllaRegia(new Dictionary<string, object> { ["host"] = "recDone", ["file"] = CartellaRec + "\\" + Path.GetFileName(finale) });
                    }
                });
            }) { IsBackground = false, Name = "qpd-unione" }.Start();
        }

        private void FermaRegistrazione(bool inChiusura)
        {
            if (recFf == null)
            {
                return;
            }
            ChiudiRec(true);
            if (!inChiusura)
            {
                StatoRec(false, null, null);
            }
        }
    }

    /* audio del computer (cio' che esce dalle casse) in un WAV a 16 bit. Windows non consegna nulla durante
       il silenzio: i vuoti si riempiono in base all'orologio, cosi' l'audio resta lungo quanto il video */
    internal sealed class AudioRec
    {
        private readonly WasapiLoopbackCapture cattura;
        private readonly FileStream file;
        private readonly Stopwatch ora = Stopwatch.StartNew();
        private readonly object blocco = new object();
        private readonly int canali;
        private readonly int frequenza;
        private readonly bool virgola;
        private readonly int byteCampione;
        private long scritti;
        private bool chiuso;

        public AudioRec(string percorso)
        {
            cattura = new WasapiLoopbackCapture();
            WaveFormat f = cattura.WaveFormat;
            canali = f.Channels;
            frequenza = f.SampleRate;
            byteCampione = f.BitsPerSample / 8;
            virgola = f.BitsPerSample == 32;
            if (byteCampione != 2 && byteCampione != 4)
            {
                cattura.Dispose();
                throw new Exception("formato audio del computer non gestito (" + f.BitsPerSample + " bit)");
            }
            file = new FileStream(percorso, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            file.Write(new byte[44], 0, 44);
            cattura.DataAvailable += Arrivo;
            cattura.StartRecording();
        }

        private void Riempi()
        {
            long attesi = (long)(ora.Elapsed.TotalSeconds * frequenza) * canali * 2;
            long manca = attesi - scritti;
            if (manca > frequenza * canali * 2 / 10)
            {
                manca -= manca % (canali * 2);
                var zeri = new byte[Math.Min(manca, 1 << 20)];
                while (manca > 0)
                {
                    int n = (int)Math.Min(manca, zeri.Length);
                    file.Write(zeri, 0, n);
                    scritti += n;
                    manca -= n;
                }
            }
        }

        private void Arrivo(object s, WaveInEventArgs e)
        {
            lock (blocco)
            {
                if (chiuso)
                {
                    return;
                }
                int campioni = e.BytesRecorded / byteCampione;
                /* prima i vuoti di silenzio fino all'inizio di questo blocco */
                long attesi = (long)(ora.Elapsed.TotalSeconds * frequenza) * canali * 2 - (long)campioni * 2;
                long manca = attesi - scritti;
                if (manca > frequenza * canali * 2 / 10)
                {
                    manca -= manca % (canali * 2);
                    var zeri = new byte[Math.Min(manca, 1 << 20)];
                    while (manca > 0)
                    {
                        int n = (int)Math.Min(manca, zeri.Length);
                        file.Write(zeri, 0, n);
                        scritti += n;
                        manca -= n;
                    }
                }
                if (!virgola)
                {
                    file.Write(e.Buffer, 0, e.BytesRecorded);
                    scritti += e.BytesRecorded;
                    return;
                }
                var uscita = new byte[campioni * 2];
                for (int i = 0; i < campioni; i++)
                {
                    float v = BitConverter.ToSingle(e.Buffer, i * 4);
                    if (v > 1f)
                    {
                        v = 1f;
                    }
                    else if (v < -1f)
                    {
                        v = -1f;
                    }
                    short c = (short)(v * 32767f);
                    uscita[i * 2] = (byte)c;
                    uscita[i * 2 + 1] = (byte)(c >> 8);
                }
                file.Write(uscita, 0, uscita.Length);
                scritti += uscita.Length;
            }
        }

        public void Chiudi()
        {
            try
            {
                cattura.StopRecording();
            }
            catch
            {
            }
            lock (blocco)
            {
                if (chiuso)
                {
                    return;
                }
                chiuso = true;
                Riempi();
                long dati = Math.Min(scritti, uint.MaxValue - 44);
                var w = new BinaryWriter(file, Encoding.ASCII);
                file.Position = 0;
                w.Write(Encoding.ASCII.GetBytes("RIFF"));
                w.Write((uint)(36 + dati));
                w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16);
                w.Write((short)1);
                w.Write((short)canali);
                w.Write(frequenza);
                w.Write(frequenza * canali * 2);
                w.Write((short)(canali * 2));
                w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data"));
                w.Write((uint)dati);
                w.Flush();
                file.Dispose();
            }
            try
            {
                cattura.Dispose();
            }
            catch
            {
            }
        }
    }
}
