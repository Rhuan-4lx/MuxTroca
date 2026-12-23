// MuxTroca - troca qual GPU alimenta a tela do notebook, sem reiniciar. As duas GPUs ficam
// ligadas: e como tirar o cabo do monitor da placa-mae e por na placa de video.
// Opcional: na bateria, com a tela na iGPU e nenhum programa na dGPU, entra no Eco sozinho.
//
//   MuxTroca.exe             icone na bandeja + Eco automatico
//   MuxTroca.exe alternar    passa a tela para a outra GPU
//   MuxTroca.exe m5          para a tecla M5/ROG no G-Helper (acao Personalizado): com Ctrl+Shift
//                            alterna a tela, sozinha abre o G-Helper como antes
//   MuxTroca.exe integrada   tela na iGPU
//   MuxTroca.exe dedicada    tela direto na dGPU, como o Ultimate
//   MuxTroca.exe status      mostra o estado (use com pipe: MuxTroca.exe status | cat)
//   MuxTroca.exe teste       autoteste da logica, nao toca no hardware
//
// Compilar (compilador que ja vem no Windows):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /codepage:65001 /platform:x64 /target:winexe /r:System.Management.dll /out:MuxTroca.exe MuxTroca.cs
//
// Como funciona:
// - Quem liga e desliga a dGPU e o G-Helper (Ctrl+Shift+Alt+F14 Eco, F15 Padrao): ele ja para os
//   servicos e solta a placa. Aqui so lemos o resultado pelo mesmo ATKACPI que ele usa.
// - Painel: Advanced Optimus (DDS) pelo nvcpl.dll do NVIDIA App, com as mesmas chamadas que o
//   NvCplDisplayPlugin.dll faz. NAO e documentado: uma atualizacao da NVIDIA pode mudar.
//   Ideia original: github.com/vyeos/volt (MIT); layout conferido no binario da NVIDIA.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

class Falha : Exception { public Falha(string m) : base(m) { } }

struct Dds
{
    public bool Suportado, Auto;
    public int Mux, Resposta;

    // O estado volta do processo filho pelo codigo de saida; abaixo de Base e erro.
    public const int Base = 1000;
    public int Codigo() { return Base + ((Suportado ? 1 : 0) | (Auto ? 2 : 0) | (Mux & 3) << 2 | (Resposta & 7) << 4); }
    public static Dds DoCodigo(int c)
    {
        c -= Base;
        return new Dds { Suportado = (c & 1) != 0, Auto = (c & 2) != 0, Mux = c >> 2 & 3, Resposta = c >> 4 & 7 };
    }
}

// Aviso no meio da tela durante a troca. Nao rouba o foco. Roda em thread propria porque a troca bloqueia
// a principal; nada que falhe aqui pode derrubar o processo no meio de uma troca.
class Aviso : Form
{
    public const string TITULO = "MuxTroca - aguarde";
    static Aviso aberto;
    readonly Label texto = new Label { AutoSize = true, Margin = new Padding(3, 3, 3, 14) };

    Aviso()
    {
        Text = TITULO;
        Font = new Font(SystemFonts.MessageBoxFont.FontFamily, 14);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FlowLayoutPanel tudo = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(24), BorderStyle = BorderStyle.FixedSingle };
        tudo.Controls.AddRange(new Control[] { texto, new ProgressBar { Style = ProgressBarStyle.Marquee, Width = 420, Height = 12 } });
        Controls.Add(tudo);
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { CreateParams c = base.CreateParams; c.ExStyle |= 0x08000000 | 0x80 | 0x8; return c; } // sem foco, fora do Alt+Tab, por cima
    }

    public static void Mostrar(string t)
    {
        if (aberto != null) { NaThread(aberto, delegate(Aviso a) { a.texto.Text = t; }); return; }
        ManualResetEvent pronto = new ManualResetEvent(false);
        Thread th = new Thread(delegate()
        {
            try
            {
                Application.EnableVisualStyles();
                using (Aviso a = new Aviso())
                {
                    a.texto.Text = t;
                    a.Shown += delegate { aberto = a; pronto.Set(); };
                    Application.Run(a);
                }
            }
            catch (Exception) { aberto = null; } // sem aviso, a troca segue igual
            pronto.Set();
        }) { IsBackground = true };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        pronto.WaitOne(3000);
    }

    public static void Fechar()
    {
        Aviso a = aberto;
        aberto = null;
        if (a != null) NaThread(a, delegate(Aviso x) { x.Close(); });
    }

    static void NaThread(Aviso a, Action<Aviso> acao)
    {
        try { a.BeginInvoke((Action)delegate { acao(a); }); }
        catch (InvalidOperationException) { } // ja fechou
    }
}

static class MuxTroca
{
    const int IGPU = 1, DGPU = 2;                       // MuxState da NVIDIA
    const uint ACPI_ECO = 0x00090020, ACPI_MUX = 0x00090016;
    const byte VK_SHIFT = 0x10, VK_CTRL = 0x11, VK_ALT = 0x12, VK_F12 = 0x7B, VK_F14 = 0x7D, VK_F15 = 0x7E;
    const string SERVICO_NV = "NvContainerLocalSystem"; // o ultimo que o G-Helper reinicia
    const string CHAVE = @"HKEY_CURRENT_USER\Software\MuxTroca";

    // Tempos medidos neste G713PV; aumente se a maquina for mais lenta.
    const int LIMITE_FILHO = 45000, LIMITE_TROCA = 20000, LIMITE_ECO = 45000, LIMITE_SERVICO = 60000, LIMITE_CONFIRMA = 15000, LIMITE_SOLTAR = 12000;

    // Eco automatico: a dGPU precisa ficar livre este tempo todo, conferida a cada intervalo.
    const int INTERVALO_ECO = 10000, SEGUNDOS_LIVRE = 60, MINUTOS_PAUSA = 10, MINUTOS_AVISO = 5;
    // Programa parado que so enxerga a dGPU reserva ate uns 24 KB nela; quem usa reserva MBs.
    const ulong BYTES_EM_USO = 1 << 20;
    // O proprio Windows desenhando a tela: guarda memoria na dGPU depois que a tela ja esteve nela e se
    // refaz quando a placa some. A lista da NVIDIA tambem nao os mostra.
    static readonly string[] DO_WINDOWS = { "dwm", "csrss" };

    // Tela interna deste G713PV. Depois da troca o driver a informa como DisplayPort externo, entao ela
    // e achada pelo modelo; em outro notebook, veja o seu em EnumDisplayDevices.
    const string PAINEL = @"MONITOR\CSO1702\";
    const uint HZ_IGPU = 60, HZ_DGPU = 240, GRAVAR = 1; // gravar = mesma coisa que escolher nas Configuracoes

    static readonly string Nvcpl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        @"NVIDIA Corporation\NVIDIA App\NvCpl\nvcpl.dll");

    [STAThread]
    static int Main(string[] args)
    {
        // Antes de tudo: a pessoa solta as teclas logo depois do M5.
        bool ctrlShift = (GetAsyncKeyState(VK_CTRL) & GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
        string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        if (cmd == "m5" && !ctrlShift) { Teclar(VK_CTRL, VK_SHIFT, VK_F12); return 0; } // janela do G-Helper
        if (cmd == "m5") cmd = "alternar";
        if (cmd == "--dds") return DdsFilho(int.Parse(args[1]), int.Parse(args[2]));
        if (cmd == "--painel") return PainelFilho();
        if (cmd == "teste") return Teste();
        SetProcessDPIAware();
        try
        {
            if (cmd == "") { Bandeja(); return 0; }
            if (cmd == "status") { Console.WriteLine(Status()); return 0; }
            if (cmd != "alternar" && cmd != "integrada" && cmd != "dedicada")
                throw new Falha("Use: alternar, integrada, dedicada, status ou teste.");
            // Apertar de novo com a pergunta aberta (tela congelada, talvez) e um "voltar": volta na hora.
            // Com o aviso "aguarde" na tela, apertar de novo nao faz nada.
            if (!ComTrava(delegate { Trocar(cmd); }) && !ResponderNao() && FindWindow(null, Aviso.TITULO) == IntPtr.Zero) throw new Falha("Já há uma troca em andamento.");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            if (cmd != "status") MessageBox.Show(e is Falha ? e.Message : e.ToString(), "MuxTroca", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }

    // Uma operacao por vez, entre a bandeja e os comandos.
    static bool ComTrava(Action acao)
    {
        using (Mutex m = new Mutex(false, @"Local\MuxTroca.troca"))
        {
            bool livre;
            try { livre = m.WaitOne(0); } catch (AbandonedMutexException) { livre = true; }
            if (!livre) return false;
            try { acao(); } finally { m.ReleaseMutex(); }
            return true;
        }
    }

    // ---------------------------------------------------------------- decisao

    // Passos para chegar no alvo. Nenhum deles desliga uma GPU.
    static string[] Plano(string alvo, bool eco, bool ultimate, bool auto, int mux)
    {
        if (ultimate)
        {
            if (alvo == "dedicada") return new string[0];
            throw new Falha("Não consigo trocar: o G-Helper está em Ultimate, que prende a tela na placa dedicada.\n\n" +
                "Mude para Padrão no G-Helper (ele reinicia o notebook). Depois disso a troca é na hora.");
        }
        // Fixa a tela onde foi pedida: no Automatico a NVIDIA a move sozinha quando um jogo abre.
        if (alvo == "integrada") return eco || !auto && mux == IGPU ? new string[0] : new[] { "igpu" };
        return eco ? new[] { "padrao", "dgpu" } : !auto && mux == DGPU ? new string[0] : new[] { "dgpu" };
    }

    // nosso = Eco que cabe a nos desfazer: o que ligamos, ou qualquer um que estivesse ativo ao plugar.
    static string DecidirEco(bool marcado, bool bateria, bool eco, bool nosso, double segundosLivre)
    {
        if (eco) return !bateria && nosso ? "religar" : "";
        return marcado && bateria && segundosLivre >= SEGUNDOS_LIVRE ? "desligar" : "";
    }

    static void Trocar(string alvo)
    {
        bool eco = Eco(), ultimate = Acpi(ACPI_MUX) == 0;
        // Um Eco que falhou no fim deixa a placa ligada e os servicos dela parados; o Padrao do G-Helper
        // sozinho nao os religa, porque ele ja se considera em Padrao.
        if (!eco && !ultimate && PidServico() == 0)
            throw new Falha("Não consigo trocar: o serviço da NVIDIA está parado ou reiniciando.\n\nEspere meio minuto e tente de novo. " +
                "Se continuar, feche as máquinas virtuais e, no G-Helper, clique em Eco, espere terminar e clique em Padrão.");
        Dds d = eco || ultimate ? new Dds() : LerDds();
        if (alvo == "alternar") alvo = ultimate || d.Mux == DGPU ? "integrada" : "dedicada";
        string[] passos = Plano(alvo, eco, ultimate, d.Auto, d.Mux);
        // Voltar para a integrada pode sempre: tira a tela da placa que o Otimizado cortaria.
        if (Array.IndexOf(passos, "dgpu") >= 0 && Otimizado())
            throw new Falha("Não consigo trocar: o G-Helper está em Otimizado, que corta a placa dedicada ao sair da tomada, mesmo com a tela nela.\n\n" +
                "Mude para Padrão no G-Helper e aperte o atalho de novo.");
        if (PedeConfirmacao(passos, NaBateria()) && !ConfirmarNaBateria(eco)) return;
        try
        {
            foreach (string passo in passos)
                switch (passo)
                {
                    // Pedido da pessoa: liga a placa mesmo na bateria. O Eco so volta com a tela na iGPU.
                    case "padrao": EsperarJanelaComum(); Aviso.Mostrar("Ligando a placa de vídeo dedicada, aguarde..."); LigarDgpu(); break;
                    case "igpu": MoverPainel(false, IGPU); Taxa(HZ_IGPU); break;
                    case "dgpu": Aviso.Mostrar("Trocando a tela para a placa dedicada..."); PainelNaDgpu(); break;
                }
        }
        finally { Aviso.Fechar(); }
    }

    // Na bateria um toque sem querer ligaria a placa que mais gasta.
    static bool PedeConfirmacao(string[] passos, bool bateria) { return bateria && Array.IndexOf(passos, "dgpu") >= 0; }

    static bool ConfirmarNaBateria(bool eco)
    {
        return Janela("Você está na bateria, com a tela na integrada (AMD).\r\n\r\n" +
            (eco ? "A placa dedicada (NVIDIA) está desligada.\r\nLigar ela e passar a tela para ela? Gasta mais bateria." : "Passar a tela para a dedicada (NVIDIA)? Gasta mais bateria."),
            "continua na integrada", "Continuar na integrada", eco ? "Ligar e trocar para a dedicada" : "Trocar para a dedicada") == SIM;
    }

    static string Status()
    {
        bool eco = Eco(), ultimate = Acpi(ACPI_MUX) == 0;
        string s = "dGPU: " + (eco ? "desligada (Eco)" : "ligada") + "\r\nUltimate de firmware: " + (ultimate ? "sim" : "não") +
            "\r\nPainel/telas na iGPU: " + (TelaNaIgpu() ? "sim" : "não") +
            "\r\nNa bateria: " + (NaBateria() ? "sim" : "não") + "\r\nEco na bateria: " + (Ligado("EcoNaBateria") ? "marcado" : "desmarcado");
        if (eco) return s;
        Dds d = LerDds();
        List<string> usam = QuemUsaDgpu();
        return s + "\r\nUsando a dGPU: " + (usam.Count == 0 ? "ninguém" : string.Join(", ", usam.ToArray())) + "\r\nTroca sem reiniciar: " + (d.Suportado ? "suportada" : "NÃO suportada") +
            "\r\nModo NVIDIA: " + (d.Auto ? "Automático" : d.Mux == DGPU ? "Somente NVIDIA" : "Optimus") +
            "\r\nMUX: " + (d.Mux == DGPU ? "dGPU" : d.Mux == IGPU ? "iGPU" : "?") + " (resposta " + d.Resposta + ")";
    }

    // ------------------------------------------------- liga/desliga a dGPU via G-Helper

    static bool Eco() { return Acpi(ACPI_ECO) == 1; }

    // Sai calado se a dGPU voltou a ser usada: o laco tenta de novo quando ela ficar livre.
    static void DesligarDgpu()
    {
        if (PidServico() != 0) // parado = um Eco anterior ficou pela metade; tenta de novo sem consultar o driver
        {
            Dds d = LerDds();
            if (d.Mux != IGPU) return;
            if (d.Auto) MoverPainel(false, IGPU); // no Automatico um jogo puxaria o painel no meio do desligamento
        }
        // Ultima conferencia colada no atalho. Resta a janela de ~4 s em que o G-Helper para os servicos.
        if (!NaBateria() || !Ligado("EcoNaBateria") || !DgpuLivre()) return;
        AtalhoGHelper(VK_F14);
        if (!Esperar(LIMITE_ECO, Eco)) throw new Falha("O G-Helper não entrou no Eco." + DicaGHelper);
    }

    // Nomes dos programas com memoria reservada na dGPU. Ler isto nao acorda a placa.
    static List<string> QuemUsaDgpu()
    {
        // Um LUID que nao seja reconhecidamente de outra GPU conta como dGPU: na duvida, "em uso".
        HashSet<string> outras = new HashSet<string>();
        using (RegistryKey dx = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\DirectX"))
            foreach (string nome in dx == null ? new string[0] : dx.GetSubKeyNames())
                using (RegistryKey k = dx.OpenSubKey(nome))
                {
                    long luid = Convert.ToInt64(k.GetValue("AdapterLuid", 0L));
                    if (luid != 0 && Convert.ToInt64(k.GetValue("VendorId", 0x10DE)) != 0x10DE)
                        outras.Add(string.Format("luid_0x{0:x8}_0x{1:x8}", luid >> 32, luid & 0xFFFFFFFF));
                }

        List<string> usam = new List<string>();
        int linhas = 0;
        using (ManagementObjectSearcher b = new ManagementObjectSearcher(
            "SELECT Name, TotalCommitted FROM Win32_PerfRawData_GPUPerformanceCounters_GPUProcessMemory"))
            foreach (ManagementBaseObject o in b.Get())
            {
                linhas++;
                string[] n = ((string)o["Name"]).ToLowerInvariant().Split('_'); // pid_123_luid_0x..._0x..._phys_0
                if (n.Length < 5 || outras.Contains(n[2] + "_" + n[3] + "_" + n[4])) continue;
                if (n[1] == "4" || Convert.ToUInt64(o["TotalCommitted"]) < BYTES_EM_USO) continue;
                try
                {
                    using (Process p = Process.GetProcessById(int.Parse(n[1])))
                        if (Array.IndexOf(DO_WINDOWS, p.ProcessName.ToLowerInvariant()) < 0) usam.Add(p.ProcessName);
                }
                catch (ArgumentException) { } // ja fechou
            }
        if (linhas == 0) throw new Falha("O Windows não informou quem usa cada GPU.");
        if (VmUsaDgpu()) usam.Add("máquina virtual do Hyper-V");
        return usam;
    }

    // VM com um pedaco da dGPU: o Windows recusa a remocao da placa (Kernel-PnP 225, vmwp.exe) e o Eco
    // fica pela metade. O contador acima nao a mostra. Na duvida, "em uso".
    static bool VmUsaDgpu()
    {
        int abertas = Process.GetProcessesByName("vmwp").Length;
        if (abertas == 0) return false;
        try
        {
            List<string> ligadas = Hv("SELECT Name FROM Msvm_ComputerSystem WHERE EnabledState = 2", "Name");
            Guid g;
            ligadas.RemoveAll(delegate(string n) { return !Guid.TryParse(n, out g); }); // o proprio PC tambem vem na lista
            if (ligadas.Count < abertas) return true; // sem permissao a lista vem vazia
            foreach (string id in Hv("SELECT InstanceID FROM Msvm_GpuPartitionSettingData", "InstanceID"))
                if (ligadas.Exists(delegate(string n) { return id.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0; })) return true;
            return false;
        }
        catch (ManagementException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    static List<string> Hv(string consulta, string campo)
    {
        List<string> r = new List<string>();
        using (ManagementObjectSearcher b = new ManagementObjectSearcher(@"root\virtualization\v2", consulta))
            foreach (ManagementBaseObject o in b.Get()) r.Add((string)o[campo]);
        return r;
    }

    // Monitor externo ligado na dGPU tambem conta como uso, mesmo com o painel na iGPU.
    static bool DgpuLivre() { return TelaNaIgpu() && !TelaNaDgpu() && QuemUsaDgpu().Count == 0; }

    static bool NaBateria() { return SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline; }
    static bool Ligado(string opcao) { return 1.Equals(Registry.GetValue(CHAVE, opcao, 0)); }
    static void Gravar(string opcao, bool v) { if (Ligado(opcao) != v) Registry.SetValue(CHAVE, opcao, v ? 1 : 0); }

    // ponytail: so o config padrao; o G-Helper tambem aceita um config.json ao lado do exe.
    static readonly string ConfigGHelper = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"GHelper\config.json");

    static bool Otimizado()
    {
        try { return EhOtimizado(File.ReadAllText(ConfigGHelper)); }
        catch (IOException) { return false; } // sem config, ou sendo gravado agora
        catch (UnauthorizedAccessException) { return false; }
    }

    static bool EhOtimizado(string json) { return Regex.IsMatch(json, "\"gpu_auto\"\\s*:\\s*1\\b"); }

    // Avisa ao entrar no modo errado e repete a cada MINUTOS_AVISO enquanto continuar nele.
    static bool HoraDeAvisar(string modoErrado, DateTime agora, ref DateTime proximo)
    {
        if (modoErrado == null) { proximo = DateTime.MinValue; return false; }
        if (agora < proximo) return false;
        proximo = agora.AddMinutes(MINUTOS_AVISO);
        return true;
    }

    // Laco da bandeja, em thread propria.
    static void VigiarEco(Action<string> avisar)
    {
        Stopwatch livre = new Stopwatch();
        DateTime pausa = DateTime.MinValue, ultimo = DateTime.Now;
        DateTime proximoAviso = DateTime.MinValue;
        bool avisouBarrada = false, estavaNaBateria = NaBateria();
        for (; ; Thread.Sleep(INTERVALO_ECO))
            try
            {
                // O Stopwatch conta o tempo suspenso; ao acordar a contagem recomeca.
                if ((DateTime.Now - ultimo).TotalMilliseconds > 3 * INTERVALO_ECO) livre.Reset();
                ultimo = DateTime.Now;
                if (!GHelperAberto()) { livre.Reset(); continue; } // na partida ele pode abrir depois de nos

                string modo = Acpi(ACPI_MUX) == 0 ? "Ultimate" : Otimizado() ? "Otimizado" : null;
                if (HoraDeAvisar(modo, DateTime.Now, ref proximoAviso))
                    avisar("O G-Helper está em " + modo + ", e assim não consigo trocar a tela nem cuidar do Eco. Mude para Padrão no G-Helper.");
                if (modo != null) { livre.Reset(); Gravar("EcoNosso", false); estavaNaBateria = false; continue; } // nesses modos quem manda e o G-Helper

                bool eco = Eco(), bateria = NaBateria(), marcado = Ligado("EcoNaBateria");
                // Na pausa nao: um Eco que o G-Helper concluiu atrasado ainda e nosso.
                if (!eco && DateTime.Now >= pausa) Gravar("EcoNosso", false);
                // Plugou: volta para Padrao, seja de quem for o Eco. Um Eco ligado ja na tomada fica como esta.
                if (marcado && eco && estavaNaBateria && !bateria) Gravar("EcoNosso", true);
                estavaNaBateria = bateria;
                bool candidata = marcado && bateria && !eco && DateTime.Now >= pausa && DgpuLivre();
                if (!candidata) livre.Reset(); else livre.Start();

                string acao = DecidirEco(marcado, bateria, eco, Ligado("EcoNosso"), livre.Elapsed.TotalSeconds);
                if (acao == "") { avisouBarrada = false; continue; }
                if (acao == "religar" && DateTime.Now < pausa) continue;
                if (TeclaSeriaBarrada())
                {
                    // Sem zerar a contagem: age assim que outra janela vier para a frente.
                    if (!avisouBarrada) avisar("Eco automático esperando: clique em outra janela. O Windows barra o atalho com o G-Helper ou o Gerenciador de Tarefas na frente.");
                    avisouBarrada = true;
                    continue;
                }
                avisouBarrada = false;
                livre.Reset();
                ComTrava(delegate
                {
                    if (acao == "religar") { LigarDgpu(); return; }
                    Gravar("EcoNosso", true); // antes: se cairmos no meio, a tomada ainda religa
                    DesligarDgpu();
                });
            }
            catch (Exception e)
            {
                livre.Reset();
                if (DateTime.Now < pausa) continue; // um aviso por pausa
                pausa = DateTime.Now.AddMinutes(MINUTOS_PAUSA);
                avisar("Eco automático em pausa por " + MINUTOS_PAUSA + " min: " + e.Message);
            }
    }

    static void LigarDgpu()
    {
        uint antes = PidServico();
        AtalhoGHelper(VK_F15);
        if (!Esperar(LIMITE_ECO, delegate { return !Eco(); }))
            throw new Falha("O G-Helper não religou a dGPU (modo Padrão)." + DicaGHelper);
        // Ao sair do Eco o G-Helper reinicia os servicos da NVIDIA (~20 s). Trocar o painel no meio
        // disso arrisca tela preta, entao esperamos o ultimo servico voltar com outro PID.
        // ponytail: sem nv_platform o G-Helper nao reinicia nada e isto gasta o limite inteiro.
        Esperar(LIMITE_SERVICO, delegate { uint p = PidServico(); return p != 0 && p != antes; });
        if (PidServico() == 0) throw new Falha("O serviço da NVIDIA (" + SERVICO_NV + ") não voltou. Espere um pouco e tente de novo.");
        if (!Esperar(LIMITE_ECO, delegate { return DdsE(delegate(Dds d) { return d.Suportado; }); }))
            throw new Falha("A dGPU ligou, mas o driver NVIDIA ainda não aceita a troca de painel. Tente de novo em alguns segundos.");
    }

    const string DicaGHelper = "\n\nConfira se ele está aberto e sem \"skip_hotkeys\" no config.json. " +
        "Se uma janela de administrador estiver em primeiro plano, o Windows bloqueia o atalho: clique na área de trabalho e tente de novo.";

    // O Windows descarta, sem erro, a tecla enviada por programa comum quando a janela da frente e de
    // administrador (o proprio G-Helper, o Gerenciador de Tarefas) ou a tela esta bloqueada (sem janela).
    static bool TeclaSeriaBarrada()
    {
        uint pid;
        return GetWindowThreadProcessId(GetForegroundWindow(), out pid) == 0 || AcimaDeNos((int)pid);
    }

    // No pedido manual: pede o clique e, se ele nao vier, tenta assim mesmo.
    static void EsperarJanelaComum()
    {
        if (!TeclaSeriaBarrada()) return;
        Aviso.Mostrar("Clique na área de trabalho para eu poder ligar a placa dedicada.");
        Esperar(LIMITE_CONFIRMA, delegate { return !TeclaSeriaBarrada(); });
    }

    // ponytail: acesso negado tambem acontece com processo protegido (anti-cheat); ler a integridade do token se isso atrapalhar.
    static bool AcimaDeNos(int pid)
    {
        try { using (Process p = Process.GetProcessById(pid)) return p.Handle == IntPtr.Zero; }
        catch (System.ComponentModel.Win32Exception) { return true; } // acesso negado
        catch (ArgumentException) { return false; } // ja fechou
        catch (InvalidOperationException) { return false; }
    }

    static bool GHelperAberto() { return Process.GetProcessesByName("GHelper").Length > 0; }

    static void AtalhoGHelper(byte tecla)
    {
        if (!GHelperAberto()) throw new Falha("Abra o G-Helper primeiro: é ele quem liga e desliga a dGPU.");
        Teclar(VK_CTRL, VK_SHIFT, VK_ALT, tecla);
    }

    static void Teclar(params byte[] t)
    {
        for (int i = 0; i < t.Length; i++) keybd_event(t[i], 0, 0, UIntPtr.Zero);
        for (int i = t.Length - 1; i >= 0; i--) keybd_event(t[i], 0, 2, UIntPtr.Zero);
    }

    static uint PidServico()
    {
        using (ManagementObjectSearcher b = new ManagementObjectSearcher("SELECT ProcessId FROM Win32_Service WHERE State='Running' AND Name='" + SERVICO_NV + "'"))
            foreach (ManagementBaseObject o in b.Get()) return (uint)o["ProcessId"];
        return 0;
    }

    // ------------------------------------------------------------- painel (DDS)

    static void PainelNaDgpu()
    {
        IrParaDgpu(SoltarPainel, Perguntar);
    }

    const int SIM = 6, NAO = 7, SEM_RESPOSTA = 32000;

    static void IrParaDgpu(Func<int> soltar, Func<int> perguntar)
    {
        Dds antes = LerDds();
        bool autoAntes = antes.Auto;
        int resposta = NAO;
        try
        {
            // Nas 7 primeiras idas (23/12/2026) congelaram 3 das 4 que sairam da iGPU a 240 Hz e nenhuma das
            // 3 a 60 Hz. Se a pessoa subiu a taxa na mao, baixa aqui; a 60 isto nao faz nada.
            if (!autoAntes) MoverPainel(true, IGPU);
            if (antes.Mux == IGPU) Taxa(HZ_IGPU);
            MoverPainel(false, DGPU);
            Taxa(HZ_DGPU); // antes: a conferencia do painel vale para o modo final
            int painel = soltar();
            resposta = painel == LIVRE ? SIM : painel == PRESO ? SEM_RESPOSTA : perguntar();
        }
        finally { if (resposta != SIM) Reverter(autoAntes); }
        if (resposta == SEM_RESPOSTA)
            throw new Falha("A imagem na dedicada congelou ou não foi confirmada, então voltei para a integrada.\n\nNenhum programa foi fechado. Pode tentar de novo pelo atalho.");
    }

    const string PERGUNTA = "MuxTroca - qual placa fica com a tela?";

    // So quando nao deu para ler o painel ou foi preciso forcar: quem ve a tela responde, e a falta de resposta traz ela de volta.
    static int Perguntar()
    {
        Aviso.Fechar(); // senao cobre a pergunta
        int r = Janela("Antes: tela na integrada (AMD)\r\nAgora: tela na dedicada (NVIDIA)\r\n\r\nA imagem está normal, se mexendo?",
            "volta para a integrada", "Voltar para a integrada", "Continuar na dedicada");
        Anotar(r == SIM ? "resposta: continuar na dedicada" : r == NAO ? "resposta: voltar para a integrada" : "SEM RESPOSTA (congelou?)");
        return r;
    }

    // Dois botoes e contagem. Fechar, Esc ou apertar o atalho de novo valem como "nao".
    static int Janela(string pergunta, string semResposta, string nao, string sim)
    {
        int falta = LIMITE_CONFIRMA / 1000;
        bool acabou = false;
        Application.EnableVisualStyles();
        using (Form f = new Form { Text = PERGUNTA, Font = SystemFonts.MessageBoxFont, TopMost = true, StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink })
        using (System.Windows.Forms.Timer relogio = new System.Windows.Forms.Timer { Interval = 1000 })
        {
            FlowLayoutPanel tudo = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(16) };
            FlowLayoutPanel botoes = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14, 0, 0) };
            Label conta = new Label { AutoSize = true, Margin = new Padding(3, 10, 3, 0) };
            Button botaoNao = Botao(nao, DialogResult.No), botaoSim = Botao(sim, DialogResult.Yes);
            Action contar = delegate { conta.Text = "Sem resposta, " + semResposta + " em " + falta + " s."; };
            contar();
            botoes.Controls.AddRange(new Control[] { botaoNao, botaoSim }); // o foco comeca no "nao", o lado seguro
            tudo.Controls.AddRange(new Control[] { new Label { AutoSize = true, Text = pergunta }, conta, botoes });
            f.Controls.Add(tudo);
            f.CancelButton = botaoNao;
            f.Shown += delegate { f.Activate(); relogio.Start(); };
            relogio.Tick += delegate
            {
                if (--falta > 0) { contar(); return; }
                relogio.Stop();
                acabou = true;
                f.Close();
            };
            return f.ShowDialog() == DialogResult.Yes ? SIM : acabou ? SEM_RESPOSTA : NAO;
        }
    }

    static Button Botao(string texto, DialogResult r)
    {
        return new Button { Text = texto, DialogResult = r, AutoSize = true, Padding = new Padding(10, 5, 10, 5), Margin = new Padding(3, 0, 9, 0) };
    }

    static bool ResponderNao()
    {
        IntPtr j = FindWindow(null, PERGUNTA);
        return j != IntPtr.Zero && PostMessage(j, 0x10, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE conta como "voltar"
    }

    // Primeiro Optimus, que confere o MUX de verdade; so depois devolve o Automatico.
    static void Reverter(bool auto)
    {
        for (int i = 1; ; i++)
            try { MoverPainel(false, IGPU); break; }
            catch (Exception) { if (i == 3) throw; Thread.Sleep(1000); }
        Taxa(HZ_IGPU);
        if (auto) MoverPainel(true, IGPU);
    }

    static void MoverPainel(bool auto, int mux)
    {
        Driver(auto ? 1 : 0, mux);
        // No Automatico um jogo aberto pode puxar o painel para a dGPU na hora; so o modo importa.
        if (!Esperar(LIMITE_TROCA, delegate { return DdsE(delegate(Dds d) { return d.Auto == auto && (auto || d.Mux == mux); }); }))
            throw new Falha("O driver NVIDIA não concluiu a troca. Feche jogos e programas de captura e tente de novo.");
    }

    static bool DdsE(Predicate<Dds> p) { try { return p(LerDds()); } catch (Falha) { return false; } }

    static Func<int, int, Dds> Driver = RodarDds; // trocados so no Teste
    static Action<uint> Taxa = AjustarTaxa;
    static Dds LerDds() { return Driver(0, 0); }

    // Em processo separado: se a biblioteca da NVIDIA travar ou cair, a reversao ainda roda, e
    // nada aqui fica segurando a dGPU quando o Eco for cortar a energia dela.
    static Dds RodarDds(int auto, int mux)
    {
        ProcessStartInfo i = new ProcessStartInfo(Application.ExecutablePath, "--dds " + auto + " " + mux) { UseShellExecute = false };
        using (Process p = Process.Start(i))
        {
            if (!p.WaitForExit(LIMITE_FILHO)) 
            {
                try { p.Kill(); } catch (Exception) { } // saiu sozinho no ultimo instante
                throw new Falha("O driver NVIDIA não respondeu a tempo.");
            }
            if (p.ExitCode >= Dds.Base && p.ExitCode < Dds.Base + 128) return Dds.DoCodigo(p.ExitCode);
            string[] erros = { "", "NVIDIA App não encontrado (nvcpl.dll)", "serviço do NVIDIA App parado", "leitura do estado falhou",
                "o driver recusou o modo", "o driver não aplicou o modo", "esta versão do nvcpl.dll mudou" };
            throw new Falha("Troca pelo driver NVIDIA falhou: " +
                (p.ExitCode > 0 && p.ExitCode < erros.Length ? erros[p.ExitCode] : "código 0x" + p.ExitCode.ToString("X")) + ".");
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint FInit(IntPtr a, IntPtr b);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint FGet(uint id, IntPtr alvo, byte[] dados, ref ulong tam);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint FSet(uint tipo, ref ulong alvo, uint id, byte[] dados, ulong tam);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint FExec(uint flags, IntPtr alvo, int x);

    // mux 0 = so ler.
    static int DdsFilho(int auto, int mux)
    {
        IntPtr lib = LoadLibraryEx(Nvcpl, IntPtr.Zero, 0x100 | 0x800); // pasta da DLL + System32
        if (lib == IntPtr.Zero) return 1;
        FInit init = Funcao<FInit>(lib, "NvCplApiInit");
        FGet get = Funcao<FGet>(lib, "NvCplApiGetInfo");
        FSet set = Funcao<FSet>(lib, "NvCplApiSetSetting");
        FExec exec = Funcao<FExec>(lib, "NvCplApiExecute");
        if (init == null || get == null || set == null || exec == null) return 6;
        if (init(IntPtr.Zero, IntPtr.Zero) != 0) return 2;

        // u8 suportado, u8 automatico, u16, u32 mux, u32 resposta, u32 tipo de self-refresh
        byte[] e = new byte[16];
        ulong tam = 16, alvo = 0;
        if (get(23, IntPtr.Zero, e, ref tam) != 0) return 3;
        Dds d = new Dds { Suportado = e[0] != 0, Auto = e[1] != 0, Mux = BitConverter.ToInt32(e, 4), Resposta = BitConverter.ToInt32(e, 8) };
        if (mux == 0) return d.Codigo();
        if (!d.Suportado) return 4;

        byte[] pedido = new byte[16];
        pedido[0] = 1;
        pedido[1] = (byte)auto;
        pedido[4] = (byte)mux;
        if (set(1, ref alvo, 0x332, pedido, 16) != 0) return 4;
        return exec(0x10000, IntPtr.Zero, -1) == 0 ? d.Codigo() : 5;
    }

    static T Funcao<T>(IntPtr lib, string nome) where T : class
    {
        IntPtr f = GetProcAddress(lib, nome);
        return f == IntPtr.Zero ? null : (T)(object)Marshal.GetDelegateForFunctionPointer(f, typeof(T));
    }

    // ------------------------------------------------------- diagnostico do painel

    static bool testando;

    // ponytail: arquivo unico sem rotacao, umas 10 linhas por troca.
    static void Anotar(string t)
    {
        if (testando) return;
        try { File.AppendAllText(Path.ChangeExtension(Application.ExecutablePath, ".log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ") + t + "\r\n"); }
        catch (IOException) { } // o diagnostico nunca pode atrapalhar a troca
        catch (UnauthorizedAccessException) { }
    }

    const int LIVRE = 10, PRESO = 11, ILEGIVEL = 12; // codigos de saida; 0 e 1 sao de outros finais
    const uint PSR_CONFIG = 0x170, PSR_ESTADO = 0x2008; // registradores padrao do eDP

    // Em processo separado, para uma biblioteca travada nao impedir a volta.
    static int SoltarPainel()
    {
        try
        {
            using (Process p = Process.Start(Application.ExecutablePath, "--painel"))
            {
                if (p.WaitForExit(LIMITE_SOLTAR)) return p.ExitCode == LIVRE || p.ExitCode == PRESO ? p.ExitCode : ILEGIVEL;
                p.Kill(); // atrasado, ele mexeria na tela no meio da volta
                Anotar("  painel: sem resposta a tempo");
            }
        }
        catch (Exception e) { Anotar("  painel: " + e.Message); }
        return ILEGIVEL;
    }

    static int PainelFilho()
    {
        try
        {
            string tela = null;
            if (Esperar(3000, delegate { return (tela = TelaDoPainel(true)) != null; }))
                return Painel(delegate(uint endereco, int valor) { return Aux(tela, endereco, valor); }, 250);
            Anotar("  painel nao achado na dedicada");
        }
        catch (Exception e) { Anotar("  painel: " + e.Message); }
        return ILEGIVEL;
    }

    // Durante a troca o painel mostra a ultima imagem, guardada nele (PSR). Se a placa nova nao o tira
    // disso, a imagem fica congelada e o driver diz que deu tudo certo. Numa troca boa ele se solta em
    // menos de 0,5 s. Preso, desligamos e religamos o bit do PSR: desligar obriga o painel a mostrar o
    // sinal da placa, e religar o deixa como numa troca boa, pronto para a proxima.
    // aux(endereco, valor): valor negativo = ler.
    static int Painel(Func<uint, int, int> aux, int ms)
    {
        int estado = Observar(aux, ms, 6);
        if (estado != PRESO) return estado;
        int config = aux(PSR_CONFIG, -1);
        if (config < 0) return ILEGIVEL;
        int desligar = aux(PSR_CONFIG, config & ~1);
        Thread.Sleep(ms);
        int religar = aux(PSR_CONFIG, config | 1);
        Anotar("  painel preso; soltando: " + desligar + "/" + religar);
        // Desligar o PSR ja zera o estado, haja imagem boa ou nao: depois de forcar, quem confirma e a pessoa.
        // ponytail: vira LIVRE direto quando o log mostrar uma congelada que voltou de verdade.
        return Observar(aux, ms, 8) == PRESO ? PRESO : ILEGIVEL;
    }

    // Livre em duas leituras seguidas encerra; senao vale a ultima.
    static int Observar(Func<uint, int, int> aux, int ms, int vezes)
    {
        int estado = ILEGIVEL;
        for (int n = 0, livres = 0; n < vezes && livres < 2; n++)
        {
            if (n > 0) Thread.Sleep(ms);
            int c = aux(PSR_CONFIG, -1), e = aux(PSR_ESTADO, -1);
            Anotar("  config=" + c + " estado=" + e);
            estado = c < 0 || e < 0 ? ILEGIVEL : (e & 7) != 0 ? PRESO : LIVRE; // 0 = mostrando o sinal da placa; 2 = a imagem guardada
            livres = estado == LIVRE ? livres + 1 : 0;
        }
        return estado;
    }

    // So no momento da troca: o que a pessoa escolher depois fica ate a proxima.
    static void AjustarTaxa(uint hz)
    {
        string tela = null;
        int r = Esperar(5000, delegate { return (tela = TelaDoPainel(hz == HZ_DGPU)) != null; }) ? MudarHz(tela, hz, GRAVAR) : -100;
        Anotar("taxa " + hz + " Hz: " + (r == 0 ? "ok" : r == -100 ? "painel nao achado" : "recusada " + r)); // a troca em si deu certo
    }

    static int MudarHz(string tela, uint hz, uint flags)
    {
        DEVMODE m = new DEVMODE { Tamanho = (ushort)Marshal.SizeOf(typeof(DEVMODE)) };
        if (!EnumDisplaySettings(tela, -1, ref m)) return -101;
        if (m.Hz == hz && flags == GRAVAR) return 0;
        m.Hz = hz;
        return ChangeDisplaySettingsEx(tela, ref m, IntPtr.Zero, flags, IntPtr.Zero);
    }

    // Nome GDI (\\.\DISPLAY1) da tela interna, se ela estiver ligada na GPU pedida.
    static string TelaDoPainel(bool nvidia)
    {
        int cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
        DISPLAY_DEVICE d = new DISPLAY_DEVICE { cb = cb }, m = new DISPLAY_DEVICE { cb = cb };
        for (uint i = 0; EnumDisplayDevices(null, i, ref d, 0); i++)
            if ((d.StateFlags & 1) != 0 && d.DeviceID.Contains("VEN_10DE") == nvidia)
                for (uint j = 0; EnumDisplayDevices(d.DeviceName, j, ref m, 0); j++)
                    if ((m.StateFlags & 1) != 0 && m.DeviceID.StartsWith(PAINEL)) return d.DeviceName;
        return null;
    }

    // Le (valor negativo) ou escreve um byte do painel pelo canal AUX da NVIDIA. Nao documentado: formato do
    // MechControl-RE, conferido lendo este painel. Negativo = falhou.
    static int Aux(string tela, uint endereco, int valor)
    {
        FNvInit init = Nv<FNvInit>(0x0150E828);
        FNvId id = Nv<FNvId>(0xAE457190);
        FNvAux aux = Nv<FNvAux>(0x8EB56969);
        if (init == null || id == null || aux == null) return -1;
        uint n = 0;
        int r = init();
        if (r == 0) r = id(tela, out n);
        if (r != 0) return r;
        byte[] p = new byte[0x68];
        BitConverter.GetBytes(0x10028u).CopyTo(p, 0);
        BitConverter.GetBytes(n).CopyTo(p, 4);
        BitConverter.GetBytes(valor < 0 ? 1u : 0u).CopyTo(p, 8); // 1 = ler, 0 = escrever
        BitConverter.GetBytes(endereco).CopyTo(p, 12);
        if (valor >= 0) p[16] = (byte)valor;
        // p[32] = quantidade de bytes menos 1: zero le ou escreve um so
        r = aux((IntPtr)n, p, (uint)p.Length);
        return r != 0 ? r : p[36] != 0 ? -1000 - p[36] : p[16];
    }

    static T Nv<T>(uint id) where T : class
    {
        IntPtr f = NvQueryInterface(id);
        return f == IntPtr.Zero ? null : (T)(object)Marshal.GetDelegateForFunctionPointer(f, typeof(T));
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FNvInit();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)] delegate int FNvId(string tela, out uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FNvAux(IntPtr h, [In, Out] byte[] p, uint flags);

    [StructLayout(LayoutKind.Explicit, Size = 220)] struct DEVMODE // DEVMODEW
    {
        [FieldOffset(68)] public ushort Tamanho;
        [FieldOffset(168)] public uint Bits;
        [FieldOffset(172)] public uint Largura;
        [FieldOffset(176)] public uint Altura;
        [FieldOffset(184)] public uint Hz;
    }

    // ------------------------------------------------------------------ bandeja

    static void Bandeja()
    {
        bool primeiro;
        using (new Mutex(true, @"Local\MuxTroca.bandeja", out primeiro))
        {
            if (!primeiro) return;
            Application.EnableVisualStyles();
            ContextMenuStrip menu = new ContextMenuStrip();
            ToolStripMenuItem integrada = Item(menu, "integrada", "Tela na integrada (AMD)");
            ToolStripMenuItem dedicada = Item(menu, "dedicada", "Tela na dedicada (NVIDIA)");
            menu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem ecoAuto = new ToolStripMenuItem("Eco na bateria, com a dedicada livre");
            ecoAuto.Click += delegate { Gravar("EcoNaBateria", !Ligado("EcoNaBateria")); };
            ToolStripMenuItem iniciar = new ToolStripMenuItem("Iniciar com o Windows");
            iniciar.Click += delegate
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(INICIAR))
                    if (IniciaComWindows()) k.DeleteValue("MuxTroca"); else k.SetValue("MuxTroca", "\"" + Application.ExecutablePath + "\"");
            };
            menu.Items.Add(ecoAuto);
            menu.Items.Add(iniciar);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Sair", null, delegate { Application.Exit(); });
            menu.Opening += delegate
            {
                integrada.Checked = TelaNaIgpu();
                dedicada.Checked = !integrada.Checked;
                ecoAuto.Checked = Ligado("EcoNaBateria");
                iniciar.Checked = IniciaComWindows();
            };
            using (NotifyIcon n = new NotifyIcon { Icon = Icone(), Text = "MuxTroca", ContextMenuStrip = menu, Visible = true })
            {
                menu.CreateControl();
                IntPtr janela = menu.Handle; // para o aviso voltar a esta thread
                Action<string> avisar = delegate(string t)
                {
                    menu.BeginInvoke((Action)delegate { n.ShowBalloonTip(8000, "MuxTroca", t, ToolTipIcon.Warning); });
                };
                new Thread(delegate() { VigiarEco(avisar); }) { IsBackground = true }.Start();
                Application.Run();
            }
        }
    }

    const string INICIAR = @"Software\Microsoft\Windows\CurrentVersion\Run";

    static bool IniciaComWindows()
    {
        return ("\"" + Application.ExecutablePath + "\"").Equals(Registry.GetValue(@"HKEY_CURRENT_USER\" + INICIAR, "MuxTroca", null));
    }

    static ToolStripMenuItem Item(ContextMenuStrip menu, string cmd, string texto)
    {
        ToolStripMenuItem i = new ToolStripMenuItem(texto, null, delegate { Rodar(cmd); });
        menu.Items.Add(i);
        return i;
    }

    static void Rodar(string cmd) { using (Process.Start(Application.ExecutablePath, cmd)) { } }

    static Icon Icone()
    {
        using (Bitmap b = new Bitmap(32, 32))
        using (Graphics g = Graphics.FromImage(b))
        using (Font f = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel))
        {
            g.Clear(Color.FromArgb(118, 185, 0));
            g.DrawString("M", f, Brushes.Black, 3, 1);
            return Icon.FromHandle(b.GetHicon()); // vive ate o processo acabar
        }
    }

    // -------------------------------------------------------------------- apoio

    static bool Esperar(int ms, Func<bool> pronto)
    {
        Stopwatch t = Stopwatch.StartNew();
        while (!pronto())
        {
            if (t.ElapsedMilliseconds > ms) return false;
            Thread.Sleep(500);
        }
        return true;
    }

    // Leitura DSTS, igual ao AsusACPI.DeviceGet do G-Helper. Negativo = nao suportado.
    static int Acpi(uint id)
    {
        using (SafeFileHandle h = CreateFile(@"\\.\ATKACPI", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero))
        {
            byte[] e = new byte[16], s = new byte[16];
            BitConverter.GetBytes(0x53545344u).CopyTo(e, 0);
            BitConverter.GetBytes(8u).CopyTo(e, 4);
            BitConverter.GetBytes(id).CopyTo(e, 8);
            uint n;
            if (h.IsInvalid || !DeviceIoControl(h, 0x0022240C, e, 16, s, 16, out n, IntPtr.Zero))
                throw new Falha("Não consegui falar com o firmware da ASUS (ATKACPI).");
            return BitConverter.ToInt32(s, 0) - 65536;
        }
    }

    static bool TelaNaIgpu() { return TemTela(false); }
    static bool TelaNaDgpu() { return TemTela(true); }

    static bool TemTela(bool nvidia)
    {
        DISPLAY_DEVICE d = new DISPLAY_DEVICE { cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE)) };
        for (uint i = 0; EnumDisplayDevices(null, i, ref d, 0); i++)
            if ((d.StateFlags & 1) != 0 && d.DeviceID.StartsWith(@"PCI\") && d.DeviceID.Contains("VEN_10DE") == nvidia) return true;
        return false;
    }

    static int Teste()
    {
        testando = true;
        List<string> erros = new List<string>();
        Action<string, string, bool, bool, bool, int> caso = delegate(string quer, string alvo, bool eco, bool ult, bool auto, int mux)
        {
            string deu;
            try { deu = string.Join(",", Plano(alvo, eco, ult, auto, mux)); } catch (Falha) { deu = "falha"; }
            if (deu != quer) erros.Add(alvo + " eco=" + eco + " ult=" + ult + " auto=" + auto + " mux=" + mux + ": quer [" + quer + "] deu [" + deu + "]");
        };
        caso("", "integrada", false, false, false, IGPU);
        caso("igpu", "integrada", false, false, true, IGPU);         // tira do Automatico
        caso("igpu", "integrada", false, false, false, DGPU);
        caso("igpu", "integrada", false, false, true, DGPU);         // jogo aberto no Automatico
        caso("", "integrada", true, false, false, 0);                // Eco: a tela ja esta na iGPU
        caso("dgpu", "dedicada", false, false, true, IGPU);
        caso("dgpu", "dedicada", false, false, true, DGPU);          // fixa o que o Automatico moveu
        caso("", "dedicada", false, false, false, DGPU);
        caso("padrao,dgpu", "dedicada", true, false, false, 0);
        caso("", "dedicada", false, true, false, 0);
        caso("falha", "integrada", false, true, false, 0);
        if (!PedeConfirmacao(new[] { "padrao", "dgpu" }, true) || !PedeConfirmacao(new[] { "dgpu" }, true) || PedeConfirmacao(new[] { "dgpu" }, false) ||
            PedeConfirmacao(new[] { "igpu" }, true) || PedeConfirmacao(new string[0], true)) erros.Add("confirmacao na bateria");
        if (!EhOtimizado("{\"gpu_mode\": 1, \"gpu_auto\": 1}") || !EhOtimizado("\"gpu_auto\":1,") || EhOtimizado("\"gpu_auto\": 0") || EhOtimizado("\"gpu_auto\": 10") || EhOtimizado(""))
            erros.Add("modo otimizado");
        DateTime t0 = new DateTime(2026, 1, 1), prox = DateTime.MinValue;
        bool[] avisos = { HoraDeAvisar(null, t0, ref prox), HoraDeAvisar("x", t0, ref prox), HoraDeAvisar("x", t0.AddMinutes(4), ref prox), HoraDeAvisar("x", t0.AddMinutes(5), ref prox),
            HoraDeAvisar(null, t0.AddMinutes(6), ref prox), HoraDeAvisar("x", t0.AddMinutes(6), ref prox) };
        if (string.Join(",", avisos) != "False,True,False,True,False,True") erros.Add("aviso a cada 5 min: " + string.Join(",", avisos));
        Action<string, bool, bool, bool, bool, double> casoEco = delegate(string quer, bool marcado, bool bateria, bool eco, bool nosso, double seg)
        {
            string deu = DecidirEco(marcado, bateria, eco, nosso, seg);
            if (deu != quer) erros.Add("eco marcado=" + marcado + " bateria=" + bateria + " eco=" + eco + " nosso=" + nosso + " seg=" + seg + ": [" + deu + "]");
        };
        casoEco("desligar", true, true, false, false, SEGUNDOS_LIVRE);
        casoEco("", true, true, false, false, SEGUNDOS_LIVRE - 1);
        casoEco("", false, true, false, false, 999);  // opcao desmarcada
        casoEco("", true, false, false, false, 999);  // na tomada nunca desliga
        casoEco("religar", true, false, true, true, 0);
        casoEco("religar", false, false, true, true, 0); // desmarcou depois: a tomada ainda religa
        casoEco("", true, false, true, false, 0);     // Eco escolhido a mao fica
        casoEco("", true, true, true, true, 999);
        for (int c = Dds.Base; c < Dds.Base + 128; c++) if (Dds.DoCodigo(c).Codigo() != c) erros.Add("codigo " + c);

        // Reversao com um driver que falha duas vezes: tem de insistir e acabar em Automatico na iGPU.
        Dds sim = new Dds { Suportado = true, Mux = DGPU };
        int falhas = 2;
        List<string> pedidos = new List<string>();
        Driver = delegate(int a, int m)
        {
            if (m == 0) return sim;
            if (falhas-- > 0) throw new Falha("simulada");
            pedidos.Add(a + "/" + m);
            sim = new Dds { Suportado = true, Auto = a == 1, Mux = m };
            return sim;
        };
        Taxa = delegate(uint hz) { pedidos.Add(hz + "hz"); }; // senao o teste mudaria a tela de verdade
        Reverter(true);
        if (string.Join(",", pedidos.ToArray()) != "0/1,60hz,1/1" || sim.Mux != IGPU || !sim.Auto) erros.Add("reversao: " + string.Join(",", pedidos.ToArray()));
        falhas = 99;
        try { Reverter(true); erros.Add("reversao impossivel nao avisou"); } catch (Falha) { }

        // Painel simulado: comeca com o estado dado, solta sozinho apos N leituras ou quando o PSR e desligado.
        Action<string, int, int, bool, int, string> painel = delegate(string nome, int config, int soltaEm, bool obedece, int quer, string escritas)
        {
            int estado = 2, leituras = 0;
            string escreveu = "";
            int deu = Painel(delegate(uint e, int v)
            {
                if (config < 0) return -6;
                if (v >= 0) { escreveu += v + " "; config = v; if (obedece && (v & 1) == 0) estado = 0; return 0; }
                if (e == PSR_CONFIG) return config;
                return leituras++ >= soltaEm ? 0 : estado;
            }, 1);
            if (deu != quer || escreveu.Trim() != escritas) erros.Add("painel " + nome + ": " + deu + " [" + escreveu + "]");
        };
        painel("boa, como as 19:17", 5, 1, false, LIVRE, "");
        painel("congelada, como as 19:16", 5, 999, true, ILEGIVEL, "4 5");
        painel("nao obedece", 5, 999, false, PRESO, "4 5");
        painel("PSR ja desligado e ainda presa", 4, 999, false, PRESO, "4 5");
        painel("ilegivel", -1, 999, false, ILEGIVEL, "");

        const uint SO_VALIDAR = 2; // CDS_TEST: o Windows confere a taxa sem mexer na tela
        string tela = TelaDoPainel(false) ?? TelaDoPainel(true);
        if (tela == null) erros.Add("tela interna nao achada");
        else foreach (uint hz in new[] { HZ_IGPU, HZ_DGPU }) if (MudarHz(tela, hz, SO_VALIDAR) != 0) erros.Add(hz + " Hz recusado");

        // Ida completa: estado do painel, resposta, modo de partida, pedidos esperados e se tem de avisar.
        Action<int, int, bool, string, bool> ida = delegate(int p, int resposta, bool auto, string quer, bool avisa)
        {
            falhas = 0;
            pedidos.Clear();
            sim = new Dds { Suportado = true, Auto = auto, Mux = IGPU };
            bool avisou = false;
            try { IrParaDgpu(delegate { return p; }, delegate { pedidos.Add("pergunta"); return resposta; }); } catch (Falha) { avisou = true; }
            string deu = string.Join(",", pedidos.ToArray());
            if (deu != quer || avisou != avisa) erros.Add("ida painel=" + p + " resposta=" + resposta + " auto=" + auto + ": [" + deu + "] avisou=" + avisou);
        };
        ida(LIVRE, NAO, false, "1/1,60hz,0/2,240hz", false);
        ida(LIVRE, NAO, true, "60hz,0/2,240hz", false);
        ida(PRESO, SIM, false, "1/1,60hz,0/2,240hz,0/1,60hz", true); // congelou: volta sem perguntar e avisa
        ida(PRESO, SIM, true, "60hz,0/2,240hz,0/1,60hz,1/1", true);
        ida(ILEGIVEL, SIM, false, "1/1,60hz,0/2,240hz,pergunta", false);
        ida(ILEGIVEL, SEM_RESPOSTA, false, "1/1,60hz,0/2,240hz,pergunta,0/1,60hz", true);
        ida(ILEGIVEL, NAO, false, "1/1,60hz,0/2,240hz,pergunta,0/1,60hz", false);
        Console.WriteLine(erros.Count == 0 ? "ok" : string.Join("\r\n", erros.ToArray()));
        return erros.Count == 0 ? 0 : 1;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevices(string dev, uint i, ref DISPLAY_DEVICE d, uint flags);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string tela, int i, ref DEVMODE m);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsEx(string tela, ref DEVMODE m, IntPtr h, uint flags, IntPtr l);
    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr janela, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string classe, string titulo);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr NvQueryInterface(uint id);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryEx(string arq, IntPtr r, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr lib, string nome);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string n, uint acesso, uint share, IntPtr seg, uint modo, uint flags, IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint cod, byte[] e, uint te, byte[] s, uint ts, out uint n, IntPtr o);
}
