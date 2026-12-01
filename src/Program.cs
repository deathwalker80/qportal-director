using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Forms;

namespace QPortalDirector
{
    internal static class Program
    {
        public const string Nome = "Q-Portal Director";
        public const string Versione = "0.8.1 Beta";

        private static readonly Dictionary<string, Assembly> Caricate = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

        /* Q-Portal Receiver = monitor di rete: lo stesso programma avviato come QPortalReceiver.exe (o con /receiver) */
        public const string NomeReceiver = "Q-Portal Receiver";
        public static bool Ricevitore;

        [STAThread]
        private static void Main(string[] args)
        {
            string exe = Path.GetFileNameWithoutExtension(Application.ExecutablePath);
            Ricevitore = exe.IndexOf("receiver", StringComparison.OrdinalIgnoreCase) >= 0 || exe.IndexOf("ricevitore", StringComparison.OrdinalIgnoreCase) >= 0 ||
                Array.Exists(args, a => a.TrimStart('/', '-').Equals("receiver", StringComparison.OrdinalIgnoreCase));

            /* le librerie WebView2 viaggiano dentro l'exe: si caricano da qui quando servono */
            AppDomain.CurrentDomain.AssemblyResolve += Risolvi;

            bool nuova;
            using (var istanza = new Mutex(true, Ricevitore ? "QPortalDirector_Ricevitore" : "QPortalDirector_IstanzaUnica", out nuova))
            {
                if (!nuova)
                {
                    MessageBox.Show((Ricevitore ? NomeReceiver : Nome) + " è già aperto su questo computer.", Ricevitore ? NomeReceiver : Nome,
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Avvia();
            }
        }

        /* separato da Main: i tipi WebView2 vengono toccati solo dopo l'aggancio di AssemblyResolve */
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Avvia()
        {
            if (!Director.Prepara())
            {
                return;
            }
            Application.Run(new Director());
        }

        private static Assembly Risolvi(object sender, ResolveEventArgs e)
        {
            string nome = new AssemblyName(e.Name).Name;
            lock (Caricate)
            {
                Assembly gia;
                if (Caricate.TryGetValue(nome, out gia))
                {
                    return gia;
                }
                using (Stream st = Assembly.GetExecutingAssembly().GetManifestResourceStream("lib." + nome + ".dll"))
                {
                    if (st == null)
                    {
                        return null;
                    }
                    using (var ms = new MemoryStream())
                    {
                        st.CopyTo(ms);
                        Assembly a = Assembly.Load(ms.ToArray());
                        Caricate[nome] = a;
                        return a;
                    }
                }
            }
        }
    }
}
