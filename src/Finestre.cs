using System.Drawing;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;

namespace QPortalDirector
{
    /* finestra della regia: schermo principale, massimizzata */
    internal sealed class RegiaForm : Form
    {
        public readonly WebView2 Web;

        public RegiaForm()
        {
            Text = Program.Nome + " " + Program.Versione;
            BackColor = Color.FromArgb(11, 9, 9);
            StartPosition = FormStartPosition.Manual;
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            Bounds = new Rectangle(area.X + 40, area.Y + 40, area.Width - 80, area.Height - 80);
            MinimumSize = new Size(1100, 680);
            WindowState = FormWindowState.Maximized;
            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch
            {
            }

            Web = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.FromArgb(11, 9, 9),
                AllowExternalDrop = true
            };
            Controls.Add(Web);
        }
    }

    /* finestra di uscita: a schermo intero sul maxischermo (HDMI) */
    internal sealed class UscitaForm : Form
    {
        public readonly WebView2 Web;
        /* pagina web in onda: sta sopra l'uscita e compare solo quando una voce "Pagina web" e' in onda */
        public readonly WebView2 Sito;
        /* schermo di attesa del ricevitore (uscita remota non ancora collegata) */
        public readonly Label Attesa;
        public bool SchermoIntero;

        public UscitaForm()
        {
            Text = Program.Nome + " · Uscita";
            BackColor = Color.Black;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = true;
            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch
            {
            }

            Web = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.Black
            };
            Controls.Add(Web);

            Sito = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.Black,
                AllowExternalDrop = false,
                Visible = false
            };
            Controls.Add(Sito);
            Sito.BringToFront();

            Attesa = new Label
            {
                Dock = DockStyle.Fill,
                BackColor = Color.Black,
                ForeColor = Color.FromArgb(232, 226, 228),
                Font = new Font("Segoe UI", 20f, FontStyle.Regular),
                TextAlign = ContentAlignment.MiddleCenter,
                Visible = false
            };
            Controls.Add(Attesa);
        }

        /* area (in frazioni della finestra) occupata dalla pagina web in onda: tutta la finestra, o l'area visibile tarata */
        private double sx0 = 0, sy0 = 0, sx1 = 1, sy1 = 1;

        public void RiquadroSito(double x0, double y0, double x1, double y1)
        {
            if (double.IsNaN(x0) || double.IsNaN(y0) || double.IsNaN(x1) || double.IsNaN(y1) || x1 - x0 < 0.02 || y1 - y0 < 0.02)
            {
                x0 = 0;
                y0 = 0;
                x1 = 1;
                y1 = 1;
            }
            sx0 = System.Math.Max(0, x0);
            sy0 = System.Math.Max(0, y0);
            sx1 = System.Math.Min(1, x1);
            sy1 = System.Math.Min(1, y1);
            PosaSito();
        }

        /* area visibile dentro un rettangolo di w x h punti (registrazione e trasmissione riprendono solo quella) */
        public Rectangle AreaVisibile(int w, int h)
        {
            if (sx0 <= 0 && sy0 <= 0 && sx1 >= 1 && sy1 >= 1)
            {
                return new Rectangle(0, 0, w, h);
            }
            int x = (int)System.Math.Round(w * sx0);
            int y = (int)System.Math.Round(h * sy0);
            int vw = System.Math.Max(2, (int)System.Math.Round(w * sx1) - x);
            int vh = System.Math.Max(2, (int)System.Math.Round(h * sy1) - y);
            return new Rectangle(x, y, System.Math.Min(vw, w - x), System.Math.Min(vh, h - y));
        }

        private void PosaSito()
        {
            if (sx0 <= 0 && sy0 <= 0 && sx1 >= 1 && sy1 >= 1)
            {
                if (Sito.Dock != DockStyle.Fill)
                {
                    Sito.Dock = DockStyle.Fill;
                }
                return;
            }
            Size c = ClientSize;
            int x = (int)System.Math.Round(c.Width * sx0);
            int y = (int)System.Math.Round(c.Height * sy0);
            int w = System.Math.Max(16, (int)System.Math.Round(c.Width * sx1) - x);
            int h = System.Math.Max(16, (int)System.Math.Round(c.Height * sy1) - y);
            Sito.Dock = DockStyle.None;
            Sito.Bounds = new Rectangle(x, y, w, h);
        }

        protected override void OnResize(System.EventArgs e)
        {
            base.OnResize(e);
            if (Sito != null)
            {
                PosaSito();
            }
        }

        public void APienoSchermo(Screen s)
        {
            SchermoIntero = true;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = s.Bounds;
        }

        public void InFinestra(Screen s)
        {
            SchermoIntero = false;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.Sizable;
            Rectangle a = s.WorkingArea;
            int w = System.Math.Min(1280, a.Width - 80);
            int h = w * 9 / 16;
            Bounds = new Rectangle(a.X + (a.Width - w) / 2, a.Y + (a.Height - h) / 2, w, h);
        }
    }

    /* finestra per l'accesso ai siti: si apre sullo schermo della regia, cookie e password restano nel programma */
    internal sealed class AccessoForm : Form
    {
        public readonly WebView2 Web;

        public AccessoForm()
        {
            Text = Program.Nome + " · Accesso ai siti";
            BackColor = Color.FromArgb(11, 9, 9);
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = true;
            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch
            {
            }
            Rectangle a = Screen.PrimaryScreen.WorkingArea;
            int w = System.Math.Min(1280, a.Width - 80);
            int h = System.Math.Min(860, a.Height - 60);
            Bounds = new Rectangle(a.X + (a.Width - w) / 2, a.Y + (a.Height - h) / 2, w, h);

            Web = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.White
            };
            Controls.Add(Web);
        }
    }
}
