# NoFocusLoss 2.0 — versão de trabalho

Esta pasta contém a primeira modernização da interface e do gerenciamento de processos do NoFocusLoss.

## O que mudou

- Interface WPF redesenhada em tema escuro.
- Dashboard de processos com estado de injeção.
- Perfis de executáveis e auto-injeção opcional por perfil.
- Histórico local e exportação CSV.
- Configurações de confirmação, bandeja, inicialização e atualização automática.
- Varredura de processos em segundo plano e tratamento isolado de processos inacessíveis.

O mecanismo nativo e o injetor original foram preservados nesta etapa. A auditoria específica deles continua necessária antes de uma distribuição pública.

## Compilação

### Pelo GitHub Actions (sem instalar Visual Studio no seu PC)

O arquivo `.github/workflows/build-windows.yml` configura uma compilação em um runner Windows hospedado pelo GitHub. Depois de colocar este projeto em um repositório GitHub seu e enviar (`push`) os arquivos, abra a aba **Actions**, entre no workflow **Build NoFocusLoss 2.0 (Windows)** e baixe o artefato `NoFocusLoss-2.0-Windows-Release` quando a execução terminar com sucesso. O workflow compila a solução e verifica a presença do executável, das duas DLLs nativas e do injetor antes de publicar o artefato.

O repositório original do autor não possui esse workflow; esta configuração foi acrescentada à nossa cópia de trabalho. O GitHub Actions só compila depois que um workflow é incluído no repositório e acionado por um evento ou manualmente.

### Localmente (alternativa)

1. Instale o Visual Studio 2022 com as cargas de trabalho **Desenvolvimento para desktop com C++** e **Desenvolvimento para desktop com .NET**.
2. Confirme que o .NET Framework 4.8 Developer Pack, o MSVC v143 e o Windows 10/11 SDK estão disponíveis.
3. Abra `NoFocusLoss.sln`, selecione `Release` e `Any CPU` e compile a solução.
4. Verifique se `NoFocusLossGUI.exe`, `NoFocusLoss.dll`, `NoFocusLoss64.dll` e `SharpestInjector.dll` foram colocados em `NoFocusLossGUI\bin\Release`.

## Dados locais

Configurações, perfis e histórico ficam em `%LOCALAPPDATA%\\NoFocusLoss`.

## Segurança

O programa utiliza injeção de DLL em outro processo e modifica o tratamento de mensagens da janela. Pode causar travamentos ou encerramento do aplicativo-alvo. Não use em jogos multiplayer, anti-cheat ou aplicações protegidas.

## Estado de validação

Esta entrega é código-fonte de trabalho. O XAML e os arquivos de projeto foram verificados estruturalmente, mas a compilação e os testes de execução precisam ser feitos no Windows com Visual Studio.
