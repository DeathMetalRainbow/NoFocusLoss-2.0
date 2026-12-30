# NoFocusLoss 2.0 — auditoria e primeira modernização

## Escopo desta primeira etapa

A interface WPF foi redesenhada e o gerenciamento ao redor do mecanismo original foi reorganizado. O código nativo `NoFocusLoss.cpp`, o projeto `SharpestInjector` e a implementação do MinHook foram preservados sem alterações nesta etapa.

## Problemas identificados no original

1. O evento `Refresh` limpava a lista auxiliar, mas não limpava `Processes.Items`; atualizações sucessivas podiam duplicar processos na interface.
2. `Injector.Inject()` retornava um `IntPtr`, mas o código original ignorava o resultado e movia o processo para a lista de injetados mesmo quando a injeção falhava.
3. `Injector.Unload()` retornava `bool`, mas o resultado também era ignorado pela interface.
4. `PeFile.Parse("NoFocusLoss.dll")` e `PeFile.Parse("NoFocusLoss64.dll")` dependiam do diretório de trabalho atual, não necessariamente da pasta do executável.
5. A enumeração de processos era síncrona na thread da interface e podia deixar a janela sem resposta.
6. Não havia tratamento isolado para processos encerrados durante a enumeração, processos protegidos ou acesso negado.
7. A lista de processos injetados existia apenas em memória e não era reconstruída ao iniciar o aplicativo.

## Implementado na primeira modernização

- Nova interface WPF escura, com navegação para Overview, Applications, Activity log, Settings e About.
- Atualização assíncrona da lista de processos.
- Uma única lista de processos, com identificação de DLL já carregada quando ela aparece entre os módulos do processo.
- Seleção de arquitetura x86/x64 e carregamento das DLLs a partir da pasta do executável.
- A interface só apresenta sucesso quando o retorno do injetor indica sucesso.
- Resultado de descarregamento verificado.
- Confirmação para injeção manual (ativada por padrão).
- Perfis de aplicativos com injeção automática opcional (desativada por padrão).
- Atualização automática de cinco segundos quando habilitada ou quando há perfis com auto-injeção.
- Histórico local de eventos, com limite de 500 entradas e exportação CSV.
- Configurações XML em `%LOCALAPPDATA%\\NoFocusLoss`.
- Opção de minimizar para a bandeja e iniciar com o Windows.
- Versão do assembly atualizada para 2.0.0.0.

## Riscos do mecanismo nativo que permanecem para uma etapa própria

- `DllMain` executa inicialização de MinHook, enumeração de janelas e substituição de WndProc durante `DLL_PROCESS_ATTACH`, sob o loader lock. Isso pode criar risco de deadlock ou travamento em certos processos.
- A janela selecionada pelo método `GetMainWindow()` é baseada principalmente na maior área de janela enumerada; não há configuração do HWND-alvo pelo usuário.
- O código nativo não valida de forma robusta todos os resultados de `SetWindowLongPtr` e das operações de hook.
- A injeção e o descarregamento usam threads remotas e esperas sem timeout no injetor. Uma falha no alvo pode deixar a operação aguardando por tempo indefinido.
- O método de descarregamento e o tratamento de retorno de `FreeLibraryAndExitThread` precisam de auditoria específica antes de serem considerados confiáveis em todos os cenários.
- O projeto original afeta somente a janela principal e pode dificultar o uso dos controles da barra de título quando o jogo captura o mouse.

## Limitações de validação desta entrega

O ambiente de preparação desta alteração não dispõe de Visual Studio/MSBuild para Windows nem do compilador MSVC v143. Portanto, os arquivos XAML e de projeto foram validados como XML, e os nomes dos handlers XAML foram conferidos estaticamente, mas **a solução ainda não foi compilada nem executada no Windows**.

Antes de distribuir a versão, é obrigatório compilar no Visual Studio 2022 com:

- Desenvolvimento para desktop com C++ (MSVC v143 e Windows 10/11 SDK).
- Desenvolvimento para desktop com .NET.
- .NET Framework 4.8 Developer Pack.

A solução deve gerar `NoFocusLoss.dll`, `NoFocusLoss64.dll` e `NoFocusLossGUI.exe` na pasta `NoFocusLossGUI\\bin\\Release`.

## Plano de testes no Windows

1. Compilar a solução em Release.
2. Abrir o aplicativo e confirmar que a lista é atualizada sem duplicações.
3. Atualizar várias vezes e alternar de páginas.
4. Selecionar processos x86 e x64 compatíveis e verificar a arquitetura exibida.
5. Testar manualmente injeção e descarregamento em um jogo compatível e não protegido.
6. Confirmar que falhas e cancelamentos não aparecem como sucesso.
7. Reiniciar o aplicativo e conferir perfis e histórico persistidos.
8. Testar exportação CSV, bandeja e inicialização com Windows.
9. Testar auto-injeção apenas em um perfil de teste, inicialmente desativado.

**Não usar em jogos multiplayer, aplicações protegidas ou processos com anti-cheat.**
