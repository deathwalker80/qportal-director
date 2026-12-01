using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace QPortalDirector
{
    /* voce "Pagina web": la pagina vera sta in un secondo WebView2 sopra l'uscita; la regia la pilota
       da lontano (clic, rotella, tasti, testo) con il protocollo DevTools, cosi' sul maxischermo
       non compare mai il puntatore; l'accesso ai siti si fa in una finestra a parte con lo stesso profilo */
    internal sealed partial class Director
    {
        /* barre di scorrimento e puntatore nascosti in tutte le pagine mostrate in uscita */
        private const string ScriptSito =
            "(function () {" +
            " var css = '::-webkit-scrollbar{width:0!important;height:0!important;display:none!important}" +
            " html{scrollbar-width:none!important} *{cursor:none!important}';" +
            " function metti() {" +
            "  var r = document.documentElement;" +
            "  if (!r) { return false; }" +
            "  var st = document.createElement('style');" +
            "  st.textContent = css;" +
            "  r.appendChild(st);" +
            "  return true;" +
            " }" +
            " if (!metti()) { document.addEventListener('readystatechange', metti, { once: true }); }" +
            "})();";

        private CoreWebView2 sito;
        private AccessoForm accesso;
        private string webUrl;
        private bool webPronto;
        private TaskCompletionSource<bool> webCaricata;
        private ulong webNavId;
        private bool webNavAttesa;
        private int webSeq = int.MinValue;
        private bool webInOnda;
        private bool webVelato;
        private bool screencast;

        private async Task PreparaSito()
        {
            if (sito != null)
            {
                return;
            }
            IntPtr crea = uscita.Sito.Handle;
            await uscita.Sito.EnsureCoreWebView2Async(ambiente);
            sito = uscita.Sito.CoreWebView2;

            CoreWebView2Settings st = sito.Settings;
            st.AreDefaultContextMenusEnabled = false;
            st.IsStatusBarEnabled = false;
            st.IsZoomControlEnabled = false;
            st.AreBrowserAcceleratorKeysEnabled = false;
            st.IsPinchZoomEnabled = false;
            st.IsSwipeNavigationEnabled = false;
            st.AreDefaultScriptDialogsEnabled = false;
            st.IsPasswordAutosaveEnabled = false;
            st.IsGeneralAutofillEnabled = false;

            await sito.AddScriptToExecuteOnDocumentCreatedAsync(ScriptSito);

            /* i link che aprirebbero una nuova finestra restano nella pagina in onda */
            sito.NewWindowRequested += (s, e) =>
            {
                e.Handled = true;
                sito.Navigate(e.Uri);
            };
            sito.DownloadStarting += (s, e) =>
            {
                e.Cancel = true;
                Avviso("La pagina in onda ha chiesto di scaricare un file: scaricamento bloccato", true);
            };
            sito.ScriptDialogOpening += (s, e) =>
            {
                Avviso("La pagina in onda ha mostrato un avviso (non visualizzato): " + e.Message, true);
            };
            sito.PermissionRequested += (s, e) =>
            {
                e.State = CoreWebView2PermissionState.Deny;
            };
            sito.ProcessFailed += (s, e) =>
            {
                Avviso("La pagina web in onda si è bloccata: premi Ricarica nella scheda Web", true);
            };
            /* il caricamento atteso e' la prima navigazione partita dopo Naviga(), non quella verso about:blank */
            sito.NavigationStarting += (s, e) =>
            {
                if (webNavAttesa && !string.Equals(e.Uri, "about:blank", StringComparison.OrdinalIgnoreCase))
                {
                    webNavAttesa = false;
                    webNavId = e.NavigationId;
                }
            };
            sito.NavigationCompleted += (s, e) =>
            {
                if (webNavId != 0 && e.NavigationId == webNavId && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                {
                    webNavId = 0;
                    webPronto = true;
                    if (webCaricata != null)
                    {
                        webCaricata.TrySetResult(e.IsSuccess);
                    }
                }
                if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled &&
                    !string.Equals(sito.Source, "about:blank", StringComparison.OrdinalIgnoreCase))
                {
                    Avviso("Pagina web non raggiungibile: " + sito.Source + " (" + e.WebErrorStatus + ")", true);
                }
                StatoWeb();
            };
            sito.SourceChanged += (s, e) => StatoWeb();
            sito.HistoryChanged += (s, e) => StatoWeb();
            sito.DocumentTitleChanged += (s, e) => StatoWeb();
            sito.GetDevToolsProtocolEventReceiver("Page.screencastFrame").DevToolsProtocolEventReceived += Fotogramma;
        }

        private async Task ComandoWeb(string cmd, Dictionary<string, object> d)
        {
            try
            {
                switch (cmd)
                {
                    case "webLogin":
                        await ApriAccesso(Testo(d, "url"));
                        return;
                    case "webClear":
                        await CancellaAccessi();
                        return;
                }
                if (sito == null)
                {
                    if (cmd == "webSnap")
                    {
                        AllUscita(new Dictionary<string, object> { ["host"] = "webSnapped", ["data"] = null });
                    }
                    else if (cmd == "web")
                    {
                        Avviso("Apri prima l'uscita", true);
                    }
                    return;
                }
                switch (cmd)
                {
                    case "webCue":
                        if (!webInOnda && !uscita.Sito.Visible && Testo(d, "url") != webUrl)
                        {
                            Imposta(d);
                            Naviga(Testo(d, "url"));
                        }
                        break;
                    case "webLoad":
                        webSeq = Intero(d, "seq");
                        Imposta(d);
                        if (!(Testo(d, "url") == webUrl && webPronto && !uscita.Sito.Visible))
                        {
                            Naviga(Testo(d, "url"));
                        }
                        break;
                    case "webShow":
                        await MostraSito(Intero(d, "seq"), Intero(d, "ms"));
                        break;
                    case "webSnap":
                        await FotografaSito();
                        break;
                    case "webHide":
                        NascondiSito();
                        break;
                    case "webVeil":
                        await VeloUscita(Vero(d, "on"), Intero(d, "ms"));
                        break;
                    case "webMute":
                        sito.IsMuted = Vero(d, "muted");
                        break;
                    case "web":
                        await Pilota(d);
                        break;
                }
            }
            catch (Exception ex)
            {
                if (cmd == "webSnap")
                {
                    AllUscita(new Dictionary<string, object> { ["host"] = "webSnapped", ["data"] = null });
                }
                Avviso("Pagina web: " + ex.Message, true);
            }
        }

        private void Imposta(Dictionary<string, object> d)
        {
            double z = Numero(d, "zoom");
            uscita.Sito.ZoomFactor = z >= 0.25 && z <= 5 ? z : 1;
            sito.IsMuted = !Vero(d, "audio");
        }

        private void Naviga(string url)
        {
            webUrl = url;
            webPronto = false;
            webNavId = 0;
            webNavAttesa = true;
            webCaricata = new TaskCompletionSource<bool>();
            sito.Navigate(url);
        }

        /* la pagina sale dal nero: velo nero dentro la pagina, si mostra, il velo si dissolve */
        private async Task MostraSito(int seq, int ms)
        {
            if (seq != webSeq)
            {
                return;
            }
            if (webCaricata != null)
            {
                await Task.WhenAny(webCaricata.Task, Task.Delay(10000));
            }
            if (seq != webSeq)
            {
                return;
            }
            webInOnda = true;
            if (!webVelato)
            {
                await Velo(true, 0);
                uscita.Sito.Visible = true;
                uscita.Sito.BringToFront();
                await Task.Delay(60);
                await Velo(false, ms);
                await AvviaScreencast();
            }
            StatoWeb();
        }

        private async Task FotografaSito()
        {
            string data = null;
            if (webInOnda && uscita.Sito.Visible)
            {
                using (var m = new MemoryStream())
                {
                    await sito.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, m);
                    data = Convert.ToBase64String(m.ToArray());
                }
            }
            AllUscita(new Dictionary<string, object> { ["host"] = "webSnapped", ["data"] = data });
        }

        private void NascondiSito()
        {
            webSeq = int.MinValue;
            webInOnda = false;
            if (sito == null)
            {
                return;
            }
            FermaScreencast();
            uscita.Sito.Visible = false;
            webUrl = null;
            webPronto = false;
            webNavId = 0;
            webNavAttesa = false;
            webCaricata = null;
            sito.Navigate("about:blank");
            StatoWeb();
        }

        /* dissolvenza al nero (B) mentre e' in onda una pagina web */
        private async Task VeloUscita(bool on, int ms)
        {
            webVelato = on;
            if (!webInOnda)
            {
                return;
            }
            if (on)
            {
                await Velo(true, ms);
                await Task.Delay(ms);
                if (webVelato && webInOnda)
                {
                    FermaScreencast();
                    uscita.Sito.Visible = false;
                }
                return;
            }
            if (!uscita.Sito.Visible)
            {
                await Velo(true, 0);
                uscita.Sito.Visible = true;
                uscita.Sito.BringToFront();
                await Task.Delay(60);
            }
            await Velo(false, ms);
            await AvviaScreencast();
        }

        private Task<string> Velo(bool on, int ms)
        {
            string js =
                "(function (on, ms) {" +
                " var v = document.getElementById('__qpd_velo');" +
                " if (!v) {" +
                "  if (!on && ms > 0) { return; }" +
                "  v = document.createElement('div');" +
                "  v.id = '__qpd_velo';" +
                "  v.style.cssText = 'position:fixed;inset:0;background:#000;z-index:2147483647;pointer-events:none;opacity:' + (on && ms > 0 ? 0 : (on ? 1 : 0));" +
                "  (document.body || document.documentElement).appendChild(v);" +
                "  v.getBoundingClientRect();" +
                " }" +
                " v.style.transition = 'opacity ' + ms + 'ms ease-in-out';" +
                " v.style.opacity = on ? '1' : '0';" +
                " if (!on) { setTimeout(function () { if (v.style.opacity === '0') { v.remove(); } }, ms + 50); }" +
                "})(" + (on ? "true" : "false") + ", " + ms.ToString(CultureInfo.InvariantCulture) + ");";
            return sito.ExecuteScriptAsync(js);
        }

        /* ------------------------------------------------------------------ anteprima per la regia */

        private async Task AvviaScreencast()
        {
            if (screencast)
            {
                return;
            }
            screencast = true;
            try
            {
                await sito.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
                await sito.CallDevToolsProtocolMethodAsync("Page.startScreencast",
                    "{\"format\":\"jpeg\",\"quality\":60,\"maxWidth\":960,\"maxHeight\":540,\"everyNthFrame\":2}");
            }
            catch (Exception ex)
            {
                screencast = false;
                Avviso("Anteprima della pagina web non disponibile in regia: " + ex.Message, true);
            }
        }

        private void FermaScreencast()
        {
            if (!screencast || sito == null)
            {
                return;
            }
            screencast = false;
            sito.CallDevToolsProtocolMethodAsync("Page.stopScreencast", "{}").ContinueWith(t => { var x = t.Exception; });
        }

        private void Fotogramma(object sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs e)
        {
            Dictionary<string, object> p;
            try
            {
                p = json.Deserialize<Dictionary<string, object>>(e.ParameterObjectAsJson);
            }
            catch
            {
                return;
            }
            object sid;
            if (p.TryGetValue("sessionId", out sid))
            {
                sito.CallDevToolsProtocolMethodAsync("Page.screencastFrameAck",
                    "{\"sessionId\":" + Convert.ToInt64(sid, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) + "}")
                    .ContinueWith(t => { var x = t.Exception; });
            }
            object data;
            if (screencast && p.TryGetValue("data", out data))
            {
                AllaRegia(new Dictionary<string, object> { ["host"] = "webFrame", ["data"] = data });
            }
        }

        private void StatoWeb()
        {
            if (sito == null)
            {
                return;
            }
            bool vuota = string.Equals(sito.Source, "about:blank", StringComparison.OrdinalIgnoreCase);
            AllaRegia(new Dictionary<string, object>
            {
                ["host"] = "webst",
                ["onda"] = webInOnda,
                ["url"] = vuota ? "" : sito.Source,
                ["title"] = vuota ? "" : sito.DocumentTitle,
                ["back"] = webInOnda && sito.CanGoBack,
                ["fwd"] = webInOnda && sito.CanGoForward,
                ["zoom"] = uscita.Sito.ZoomFactor
            });
        }

        /* ------------------------------------------------------------------ comandi dalla regia */

        private async Task Pilota(Dictionary<string, object> d)
        {
            if (!webInOnda)
            {
                Avviso("Nessuna pagina web in onda", true);
                return;
            }
            switch (Testo(d, "op"))
            {
                case "click":
                    {
                        double[] p = await Punto(d);
                        await Mouse("mouseMoved", p[0], p[1], 0);
                        await Mouse("mousePressed", p[0], p[1], 1);
                        await Mouse("mouseReleased", p[0], p[1], 1);
                    }
                    break;
                case "wheel":
                    {
                        double[] p = await Punto(d);
                        await sito.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", json.Serialize(new Dictionary<string, object>
                        {
                            ["type"] = "mouseWheel",
                            ["x"] = p[0],
                            ["y"] = p[1],
                            ["deltaX"] = 0,
                            ["deltaY"] = Numero(d, "dy")
                        }));
                    }
                    break;
                case "key":
                    await Tasto(Testo(d, "k"));
                    break;
                case "text":
                    await sito.CallDevToolsProtocolMethodAsync("Input.insertText", json.Serialize(new Dictionary<string, object>
                    {
                        ["text"] = Testo(d, "text")
                    }));
                    break;
                case "back":
                    if (sito.CanGoBack)
                    {
                        sito.GoBack();
                    }
                    break;
                case "fwd":
                    if (sito.CanGoForward)
                    {
                        sito.GoForward();
                    }
                    break;
                case "reload":
                    sito.Reload();
                    break;
                case "go":
                    {
                        string u = Testo(d, "url");
                        if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                            u.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                        {
                            sito.Navigate(u);
                        }
                    }
                    break;
                case "zoom":
                    {
                        double z = Numero(d, "z");
                        if (z >= 0.25 && z <= 5)
                        {
                            uscita.Sito.ZoomFactor = z;
                        }
                        StatoWeb();
                    }
                    break;
            }
        }

        /* punto della pagina: frazioni del monitor della regia per la misura della pagina in pixel CSS */
        private async Task<double[]> Punto(Dictionary<string, object> d)
        {
            double w = 1920;
            double h = 1080;
            try
            {
                object[] r = json.Deserialize<object[]>(await sito.ExecuteScriptAsync("[window.innerWidth, window.innerHeight]"));
                w = Convert.ToDouble(r[0], CultureInfo.InvariantCulture);
                h = Convert.ToDouble(r[1], CultureInfo.InvariantCulture);
            }
            catch
            {
            }
            return new[] { Math.Round(Numero(d, "fx") * w), Math.Round(Numero(d, "fy") * h) };
        }

        private Task<string> Mouse(string tipo, double x, double y, int clic)
        {
            var p = new Dictionary<string, object>
            {
                ["type"] = tipo,
                ["x"] = x,
                ["y"] = y,
                ["button"] = clic > 0 ? "left" : "none",
                ["buttons"] = tipo == "mousePressed" ? 1 : 0,
                ["clickCount"] = clic
            };
            return sito.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", json.Serialize(p));
        }

        private async Task Tasto(string k)
        {
            int vk;
            switch (k)
            {
                case "Enter": vk = 13; break;
                case "Tab": vk = 9; break;
                case "Backspace": vk = 8; break;
                case "Escape": vk = 27; break;
                case "PageUp": vk = 33; break;
                case "PageDown": vk = 34; break;
                case "End": vk = 35; break;
                case "Home": vk = 36; break;
                default: return;
            }
            var giu = new Dictionary<string, object>
            {
                ["type"] = k == "Enter" ? "keyDown" : "rawKeyDown",
                ["key"] = k,
                ["code"] = k,
                ["windowsVirtualKeyCode"] = vk,
                ["nativeVirtualKeyCode"] = vk
            };
            if (k == "Enter")
            {
                giu["text"] = "\r";
                giu["unmodifiedText"] = "\r";
            }
            await sito.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", json.Serialize(giu));
            await sito.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", json.Serialize(new Dictionary<string, object>
            {
                ["type"] = "keyUp",
                ["key"] = k,
                ["code"] = k,
                ["windowsVirtualKeyCode"] = vk,
                ["nativeVirtualKeyCode"] = vk
            }));
        }

        /* ------------------------------------------------------------------ accesso ai siti */

        private async Task ApriAccesso(string url)
        {
            if (ambiente == null)
            {
                return;
            }
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                Avviso("Indirizzo non valido per l'accesso", true);
                return;
            }
            if (accesso == null || accesso.IsDisposed)
            {
                accesso = new AccessoForm();
                AccessoForm f = accesso;
                f.FormClosed += (s, e) =>
                {
                    if (webInOnda && sito != null)
                    {
                        sito.Reload();
                        Avviso("Finestra di accesso chiusa: pagina in onda ricaricata con l'accesso salvato", false);
                    }
                    else
                    {
                        Avviso("Finestra di accesso chiusa: l'accesso resta salvato nel programma", false);
                    }
                };
                f.Show(regia);
                await f.Web.EnsureCoreWebView2Async(ambiente);
                CoreWebView2 c = f.Web.CoreWebView2;
                c.Settings.IsPasswordAutosaveEnabled = true;
                c.Settings.IsGeneralAutofillEnabled = true;
                c.Settings.IsStatusBarEnabled = false;
                c.DocumentTitleChanged += (s, e) =>
                {
                    f.Text = Program.Nome + " · Accesso ai siti · " + c.DocumentTitle;
                };
            }
            accesso.Web.CoreWebView2.Navigate(url);
            accesso.Activate();
        }

        private async Task CancellaAccessi()
        {
            CoreWebView2 c = regia.Web.CoreWebView2;
            if (c == null)
            {
                return;
            }
            await c.Profile.ClearBrowsingDataAsync(
                CoreWebView2BrowsingDataKinds.Cookies |
                CoreWebView2BrowsingDataKinds.PasswordAutosave |
                CoreWebView2BrowsingDataKinds.GeneralAutofill |
                CoreWebView2BrowsingDataKinds.DiskCache |
                CoreWebView2BrowsingDataKinds.CacheStorage);
            if (webInOnda && sito != null)
            {
                sito.Reload();
            }
            Avviso("Accessi salvati cancellati (cookie, password, dati dei moduli)", false);
        }

        /* ------------------------------------------------------------------ utilita' */

        private void AllUscita(object o)
        {
            if (uscitaPronta && uscita.Web.CoreWebView2 != null)
            {
                uscita.Web.CoreWebView2.PostWebMessageAsJson(json.Serialize(o));
            }
        }

        private static double Numero(Dictionary<string, object> d, string k)
        {
            object v;
            if (!d.TryGetValue(k, out v) || v == null)
            {
                return 0;
            }
            try
            {
                return Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
            catch
            {
                return 0;
            }
        }

        private static int Intero(Dictionary<string, object> d, string k)
        {
            return (int)Math.Round(Numero(d, k));
        }

        private static bool Vero(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v is bool && (bool)v;
        }
    }
}
