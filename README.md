# SearchPC

[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)](https://dotnet.microsoft.com/) ![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4) [![MIT](https://img.shields.io/badge/licen%C3%A7a-MIT-green)](LICENSE)

Pesquisa instantânea de arquivos para Windows em **.NET 8 / WPF**, inspirada no
**Everything** (voidtools) e no **Spotlight** do macOS.

- **Visual moderno (Fluent / Windows 11)** — barra de título própria com **Mica**, tema claro/escuro
  (ou seguindo o Windows), cor de destaque configurável, cantos arredondados, navegação lateral,
  chips de filtro, opções de pesquisa dentro da caixa (Aa · ab · á · caminho · .*), estados vazios.
- **Janela principal (estilo Everything)** — lista virtual com milhões de itens, colunas
  Nome / Caminho / Tamanho / Tipo / Modificado, ordenação por coluna, favoritos, arrastar para o
  Explorer, exportar CSV, resultados que se atualizam sozinhos.
- **Pesquisa rápida (estilo Spotlight do macOS)** — `Alt+Espaço` em qualquer lugar: barra flutuante
  com **vidro acrílico**, "Melhor resultado" + grupos por tipo, ícone do item ao lado do campo,
  pré-visualização (miniatura, tipo, tamanho, datas), **calculadora** (`15% de 300`, `sqrt(81)`),
  **pesquisa na web**, **recentes**, **aprendizado com o uso**, `Ctrl+1…9` para abrir direto e animação.
- **Configurações** (página "Ajustes", estilo app Configurações do Windows 11), tudo salvo na hora:
  - Spotlight: ativar, atalho (gravador de teclas), posição (topo/centro), tamanho, efeito de fundo
    (acrílico/Mica/sólido), painel de pré-visualização, nº de resultados, animações,
    categorias exibidas, priorizar apps, ocultar pastas de sistema, arquivos ocultos,
    calculadora, web (Google/Bing/DuckDuckGo), recentes, aprender com o uso.
  - Aparência: tema, cor de destaque, efeito da janela, linhas compactas.
  - Indexação: modo (NTFS/varredura), unidades, removíveis, pastas excluídas, reindexar.
  - Geral: iniciar com o Windows, iniciar na bandeja, atalho da janela principal.
- **Bandeja do sistema**, instância única.

## Como funciona (o mesmo truque do Everything)

| Situação | Indexação | Atualização em tempo real |
|---|---|---|
| NTFS **como administrador** | Lê a MFT inteira com `FSCTL_ENUM_USN_DATA` (milhões de arquivos em segundos). Tamanho/datas são preenchidos depois, pasta por pasta, com `GetFileInformationByHandleEx(FileIdBothDirectoryInfo)`. | Lê o **USN Journal** (`FSCTL_READ_USN_JOURNAL`) a cada 0,5 s |
| Sem administrador, FAT/exFAT/ReFS | Varredura paralela das pastas (`FileSystemEnumerable`) | `FileSystemWatcher` |

- O índice fica em memória como *struct of arrays* (pouca memória, varredura paralela).
- Uma **ordenação global por nome é pré-calculada**; a pesquisa varre na ordem física e
  ordena pelos "ranks" — por isso o resultado já sai ordenado.
- Ao fechar, o índice é salvo em `%LOCALAPPDATA%\SearchPC\index.db`. No NTFS, na próxima
  abertura só as mudanças desde o último `NextUsn` são lidas do journal (abertura instantânea).

Benchmark do núcleo (2 milhões de entradas, 2 núcleos de CPU): pesquisas de 60–130 ms.
Num desktop com 8+ núcleos fica bem abaixo disso.

## Sintaxe de pesquisa (compatível com o Everything)

```
foto praia            E (espaço)          *.jpg | *.png       OU
relatorio !rascunho   NÃO                 <foto | video> 2024 agrupamento
"nota fiscal"         frase exata         IMG_????.jpg        curingas
case: ww: path: regex: file: folder: nocase: nopath: diacritics:
ext:pdf;docx   size:>10mb   size:1mb..50mb   size:huge
dm:today  dm:thisweek  dm:2024  dm:10/03/2024  dc:last7days  dm:>2024-01-01
parent:C:\Users\Eu    inpath:C:\Projetos    startwith:IMG_   endwith:_final
len:>100   depth:2   root:
audio: video: pic: doc: zip: exe: code:
```

Por padrão a pesquisa **ignora acentos** (`acao` encontra `ação`) — ative
*Pesquisar → Diferenciar acentos* para mudar. `F1` mostra a referência completa.

## Atalhos

| Atalho | Ação |
|---|---|
| `Alt+Espaço` | Pesquisa rápida (se ocupado, usa `Ctrl+Alt+Espaço`) |
| `Ctrl+Alt+F` | Janela principal |
| `Enter` / `Ctrl+Enter` | Abrir / mostrar na pasta |
| `Ctrl+C` / `Ctrl+Shift+C` | Copiar arquivo / copiar caminho |
| `Ctrl+I/B/U/M/R` | Maiúsculas / palavra inteira / caminho / acentos / regex |
| `Ctrl+D` | Adicionar aos favoritos |
| `Tab` (no Spotlight) | Abrir a pesquisa na janela principal |
| `Ctrl+1…9` (no Spotlight) | Abrir o 1º…9º resultado |
| `Ctrl+,` | Configurações |

Os atalhos podem ser trocados em **Ajustes** (clique no botão e pressione a combinação).
Tudo fica salvo em `%LOCALAPPDATA%\SearchPC\settings.json`.

## Compilar e executar

Requer o **.NET 8 SDK** (Windows 10/11).

```powershell
dotnet build SearchPC.sln -c Release
dotnet run --project src\SearchPC.App -c Release
dotnet test                                   # testes do núcleo (rodam até no Linux)

# executável único
dotnet publish src\SearchPC.App -c Release -r win-x64 --self-contained false -o dist
```

Para o modo NTFS instantâneo, use **Ferramentas → Reiniciar como administrador** ou troque
`asInvoker` por `requireAdministrator` em `src/SearchPC.App/app.manifest`.

## Estrutura

```
src/SearchPC.Core/          biblioteca (net8.0, sem UI)
  Indexing/VolumeIndex.cs     índice de um volume (arrays + cache de caminhos)
  Indexing/FileIndex.cs       volumes + ordenação global por nome
  Indexing/DirectoryScanner   varredura paralela  ·  ScanWatcher (FileSystemWatcher)
  Indexing/IndexStore.cs      persistência (index.db)
  Ntfs/NtfsJournal.cs         MFT (FSCTL_ENUM_USN_DATA) + USN Journal
  Ntfs/UsnMonitor.cs          aplica criações/exclusões/renomeações
  Ntfs/MetadataFiller.cs      tamanhos e datas por FRN
  Search/QueryParser.cs       sintaxe do Everything → árvore de consulta
  Search/SearchEngine.cs      busca paralela + ordenação
  Search/Ranker.cs            relevância estilo Spotlight (filtros, aprendizado)
  Search/Calculator.cs        calculadora do Spotlight
  IndexManager.cs             orquestração (cache → NTFS/varredura → monitores)
src/SearchPC.App/           WPF
  Themes/Controls.xaml        estilos Fluent feitos à mão (sem pacotes externos)
  Services/ThemeManager.cs    paleta claro/escuro + cor de destaque (troca em tempo real)
  Services/WindowEffects.cs   Mica/Acrílico/cantos arredondados via DWM (Windows 11)
  MainWindow                  janela principal (Everything)
  SpotlightWindow             pesquisa rápida (Spotlight)
  Views/SettingsPage          configurações · Views/SyntaxPage  referência da sintaxe
tests/SearchPC.Tests/       xUnit: sintaxe, ordenação, USN, persistência, varredura, desempenho
```

## Próximos passos possíveis

- Serviço do Windows (como o "Everything Service") para ter o modo NTFS sem rodar a UI como admin.
- Leitura direta dos registros da MFT para tamanhos/datas sem o passo por pasta.
- Pesquisa no conteúdo dos arquivos (`content:`), servidor HTTP/ETP, histórico de pesquisas.

## Licença

MIT — veja [LICENSE](LICENSE). Projeto independente, sem vínculo com a voidtools (Everything) ou a Apple (Spotlight).
