# MuxTroca

Troca qual placa de vídeo alimenta a tela do notebook, **sem reiniciar**. As duas placas continuam ligadas, como tirar o cabo do monitor da placa-mãe e colocar na placa de vídeo. É um complemento para o [G-Helper](https://github.com/seerge/g-helper), que é **obrigatório**.

> **English:** switches the laptop's internal display between the iGPU and the NVIDIA dGPU without a reboot, using NVIDIA Advanced Optimus. The usual MUX switch (Ultimate mode) needs a restart every time; this does not. It also gives you control over when the dGPU turns off on battery, instead of cutting it the moment you unplug. It is an unofficial companion to [G-Helper](https://github.com/seerge/g-helper), which is **required** and must be running in Standard mode. Tested on a single machine only: ASUS ROG Strix G713PV. To switch, create a shortcut to `MuxTroca.exe alternar` (suggested key: Ctrl+Shift+F10). The user interface is in Portuguese.

## Que problema isso resolve

**1. Trocar o MUX exigia reiniciar.** Para ligar a tela direto na placa dedicada, o modo Ultimate muda o MUX pelo firmware, e isso só vale depois de reiniciar o notebook. Para voltar, reinicia de novo. Não faz sentido fechar tudo só para mudar por onde a imagem sai. O MuxTroca usa o MUX dinâmico (NVIDIA Advanced Optimus): aperta o atalho, a tela pisca e pronto, com os programas abertos.

**2. O modo Otimizado decide por você.** Ele desliga a dedicada assim que você sai da tomada. Antes, só confere se ela está com mais de 10% de uso naquele instante, então um programa aberto e parado nela pode fechar ou travar. Com o MuxTroca, o controle fica na sua mão:

| | Otimizado | MuxTroca |
|---|---|---|
| Quando desliga a dedicada | Ao sair da tomada | Na bateria, depois de 60 segundos sem nenhum programa nela |
| Programa aberto, mas parado, na dedicada | Pode ser cortado | A placa continua ligada |
| Tela na dedicada pelo MUX dinâmico | Não percebe e pode cortar a placa | Nunca desliga com a tela nela |
| Qual placa usa a tela | Não controla | Você escolhe, pelo atalho |
| Religar na bateria | Mudando o modo no G-Helper | Pelo mesmo atalho, com confirmação |

## O que faz

- **Atalho:** passa a tela da integrada para a dedicada e vice-versa. Usa 60 Hz na integrada e 240 Hz na dedicada.
- **Eco automático na bateria (opcional):** com a tela na integrada e nenhum programa usando a dedicada por 60 segundos, pede ao G-Helper para desligá-la.
- **Atalho com a dedicada desligada:** pede confirmação, liga a placa e passa a tela para ela.
- **Ao plugar na tomada:** o G-Helper volta para Padrão (com a opção do Eco marcada).
- **Imagem congelada depois da troca:** tenta soltar o painel e, se não conseguir, volta para a integrada e avisa.
- **G-Helper em Ultimate ou Otimizado:** avisa a cada 5 minutos, porque nesses modos ele não consegue trabalhar.

## Requisitos

- [G-Helper](https://github.com/seerge/g-helper) ([baixar](https://github.com/seerge/g-helper/releases/latest/download/GHelper.exe)) aberto, em modo **Padrão** e com os atalhos ativos (sem `skip_hotkeys`). É ele quem liga e desliga a placa dedicada.
- Notebook ASUS com **NVIDIA Advanced Optimus** (MUX dinâmico).
- NVIDIA App instalado.
- Windows 11 com .NET Framework 4.8, que já vem no sistema.
- .NET 10 Desktop Runtime, exigido pelo G-Helper ([requisitos oficiais](https://github.com/seerge/g-helper/wiki/Requirements)).

## Onde foi testado

Funcionamento confirmado **somente** nesta máquina, em 23/12/2026:

| Item | Versão |
|---|---|
| Notebook | ASUS ROG Strix G713PV (BIOS 336) |
| Processador | AMD Ryzen 9 7845HX |
| Placa integrada | AMD Radeon 610M |
| Placa dedicada | NVIDIA GeForce RTX 4060 Laptop, driver 621.47 |
| Tela interna | MNH301CA3-1, 2560x1440, 60/240 Hz |
| Sistema | Windows 11 Home 26H2 (build 26300) |
| G-Helper | 0.291, com `"nv_platform": 1` |

| Recurso | Situação |
|---|---|
| Trocar a tela nos dois sentidos | Confirmado |
| Eco automático na bateria | Confirmado |
| Religar a dedicada pelo atalho | Confirmado |
| Voltar para Padrão ao plugar | Confirmado |
| Atalho por tecla do notebook, pelo G-Helper | Confirmado |
| Atalho do Windows (Ctrl+Shift+F10) | Combinação livre nesta máquina; uso ainda não confirmado |
| Voltar para a integrada quando a imagem congela | Aconteceu uma vez, em uma versão anterior |
| Soltar o painel congelado | Só em teste simulado |
| Aviso de Ultimate ou Otimizado | Só em teste simulado |

### Em outro notebook

Não há garantia de que funcione. No mínimo, é preciso ajustar no código:

- `PAINEL`: o modelo da tela interna. Para ver o seu: `Get-PnpDevice -Class Monitor -PresentOnly`.
- `HZ_IGPU` e `HZ_DGPU`: as taxas de atualização que a sua tela aceita.

## Baixar e instalar

**G-Helper oficial:** [baixar GHelper.exe](https://github.com/seerge/g-helper/releases/latest/download/GHelper.exe) · [todas as versões](https://github.com/seerge/g-helper/releases) · [site](https://g-helper.com)

### Tudo de uma vez

Cole no PowerShell. Ele cria a pasta `MuxTroca` no seu usuário, baixa o G-Helper do endereço oficial, baixa o código daqui e compila com o compilador que já vem no Windows:

```powershell
$ProgressPreference = 'SilentlyContinue'
New-Item -ItemType Directory -Force "$HOME\MuxTroca" | Out-Null
Set-Location "$HOME\MuxTroca"
Invoke-WebRequest -UseBasicParsing https://github.com/seerge/g-helper/releases/latest/download/GHelper.exe -OutFile GHelper.exe
Invoke-WebRequest -UseBasicParsing https://raw.githubusercontent.com/Rhuan-4lx/MuxTroca/main/MuxTroca.cs -OutFile MuxTroca.cs
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /platform:x64 /target:winexe /r:System.Management.dll /out:MuxTroca.exe MuxTroca.cs
```

Já tem o G-Helper? Apague a linha do `GHelper.exe`. O comando só baixa e compila, não abre nada. Depois:

1. Abra o `GHelper.exe` e deixe em **Padrão**. Na primeira vez, ele pode pedir para instalar o [.NET 10 Desktop Runtime](https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe), da Microsoft.
2. Abra o `MuxTroca.exe`.

Para atualizar o MuxTroca, clique com o botão direito no ícone "M" → **Sair** e rode o comando de novo.

### Só compilar

Se você já baixou o código, no PowerShell, dentro da pasta:

```powershell
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /platform:x64 /target:winexe /r:System.Management.dll /out:MuxTroca.exe MuxTroca.cs
```

Para conferir a lógica sem mexer no hardware:

```powershell
.\MuxTroca.exe teste | Out-Host
```

## Usar

1. Abra o `MuxTroca.exe`. Ele fica como um ícone "M" perto do relógio (clique na setinha **^** se não aparecer).
2. Com o botão direito no ícone, marque **Eco na bateria** e **Iniciar com o Windows**, se quiser.
3. Crie um atalho para trocar a tela, de um dos jeitos abaixo. O ícone só precisa ficar aberto para o Eco automático, a volta ao plugar e os avisos.

### Atalho para clicar, fixar na barra ou usar pelo teclado

A tecla padrão sugerida é **Ctrl+Shift+F10**. No PowerShell, dentro da pasta do `MuxTroca.exe`, isto cria o atalho **Trocar GPU** na área de trabalho, já com a tecla:

```powershell
$s = (New-Object -ComObject WScript.Shell).CreateShortcut("$([Environment]::GetFolderPath('Desktop'))\Trocar GPU.lnk"); $s.TargetPath = "$PWD\MuxTroca.exe"; $s.Arguments = 'alternar'; $s.Hotkey = 'Ctrl+Shift+F10'; $s.Save()
```

Ou crie à mão:

1. Clique com o botão direito na área de trabalho → **Novo** → **Atalho**.
2. No local, coloque o comando com o caminho da sua pasta:

   ```
   "C:\caminho\para\MuxTroca.exe" alternar
   ```
3. Dê o nome **Trocar GPU** e conclua.

Um clique duplo no atalho já troca a tela. Para deixá-lo na **barra de tarefas**, clique nele com o botão direito → **Fixar na barra de tarefas** (se não aparecer, clique antes em **Mostrar mais opções**).

### Mudar a tecla

1. Clique com o botão direito no atalho **Trocar GPU** → **Propriedades**.
2. Clique no campo **Tecla de atalho** e aperte a combinação que quiser.
3. Clique em **OK**.

Não precisa mexer no código. O atalho tem de continuar na área de trabalho ou no menu Iniciar para a tecla funcionar. Evite **Ctrl+Shift+F5** e **Ctrl+Shift+F12**, que o G-Helper usa por padrão. Em alguns notebooks é preciso apertar também **Fn** nas teclas F1 a F12.

### Usar uma tecla do próprio notebook (M1 a M5, ROG)

1. No G-Helper, abra **Adicional** e vá em **Combinações de teclas**.
2. Na tecla que quiser, escolha a ação **Personalizado**.
3. No campo ao lado, coloque o mesmo comando: `"C:\caminho\para\MuxTroca.exe" alternar`

Para mudar depois, é só escolher outra tecla ou outra ação no mesmo lugar.

### Comandos

| Comando | O que faz |
|---|---|
| `alternar` | Passa a tela para a outra placa |
| `integrada` | Tela na integrada |
| `dedicada` | Tela na dedicada |
| `status` | Mostra o estado atual |
| `teste` | Autoteste da lógica |

## Limites conhecidos

- **Usa funções não documentadas da NVIDIA.** Uma atualização do driver ou do NVIDIA App pode fazer parar de funcionar.
- **Não use o modo Otimizado com a tela na dedicada.** O G-Helper não percebe essa troca e pode cortar a placa ao sair da tomada.
- **Máquina virtual do Hyper-V com acesso à placa** impede o desligamento. O MuxTroca espera ela fechar; o botão Econômico (Eco) do G-Helper não confere isso.
- **Janela de administrador na frente** (G-Helper, Gerenciador de Tarefas) bloqueia o pedido ao G-Helper. O MuxTroca espera você clicar em outra janela.
- **O programa não tem assinatura digital.** O Controle Inteligente de Aplicativos do Windows pode bloqueá-lo.

## Créditos

- [G-Helper](https://github.com/seerge/g-helper), de seerge (GPL-3.0): liga e desliga a placa dedicada, e o código serviu de referência.
- [volt](https://github.com/vyeos/volt) (MIT): ideia original da troca pelo `nvcpl.dll`.
- [MechControl-RE](https://github.com/Liddo-kun/MechControl-RE): referência do formato de leitura do painel pela NVAPI.

Projeto independente, sem vínculo com ASUS, NVIDIA ou G-Helper. Use por sua conta e risco, sem garantia.

## Licença

[GPL-3.0](LICENSE)
