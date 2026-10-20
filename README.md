# SearchPC

[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)](https://dotnet.microsoft.com/) ![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4) [![Release](https://img.shields.io/github/v/release/geantrevisan/SearchPC)](https://github.com/geantrevisan/SearchPC/releases/latest) [![Build](https://github.com/geantrevisan/SearchPC/actions/workflows/build.yml/badge.svg)](https://github.com/geantrevisan/SearchPC/actions/workflows/build.yml) [![MIT](https://img.shields.io/badge/licen%C3%A7a-MIT-green)](LICENSE)

Pesquisa instantânea de arquivos para Windows em **.NET 8 / WPF**, inspirada no
**Everything** (voidtools) e no **Spotlight** do macOS. Código escrito do zero, sem usar código de nenhum dos dois.

<p align="center">
  <img src="docs/demo.gif" alt="Demonstração do SearchPC: pesquisa enquanto digita, filtros, ordenação, sintaxe avançada, Spotlight com Alt+Espaço, calculadora e configurações" width="900">
</p>

<p align="center"><a href="docs/demo.mp4">▶ Ver o vídeo em MP4</a> · gravado com o SearchPC rodando de verdade, com 1,7 milhão de arquivos indexados</p>

## Capturas de tela

| Janela principal (estilo Everything) | Pesquisa rápida (estilo Spotlight) |
|---|---|
| ![Resultados da pesquisa por "photoshop"](docs/main.png) | ![Spotlight com melhor resultado e pré-visualização](docs/spotlight.png) |
| **Calculadora no Spotlight** | **Configurações** |
| ![Calculadora: 15% de 300 = 45](docs/calculator.png) | ![Página de configurações do Spotlight](docs/settings.png) |

## Download

Baixe a versão mais recente em **[Releases](https://github.com/geantrevisan/SearchPC/releases/latest)**:

| Arquivo | Para quem |
|---|---|
| `SearchPC-Setup-<versão>.exe` | Instalador (recomendado): Menu Iniciar, atalho "SearchPC (administrador)" para o modo NTFS instantâneo, opção de iniciar com o Windows e desinstalador. Não precisa de administrador para instalar. |
| `SearchPC-<versão>-win-x64-portable.zip` | Versão portátil: descompacte e execute `SearchPC.exe`. |

Não é preciso instalar o .NET: o executável já inclui tudo. Requer Windows 10 (1809+) ou Windows 11, 64 bits.
O SearchPC **se atualiza sozinho**: uma vez por dia confere as releases do GitHub, mostra as novidades e só instala com a sua confirmação (o download é conferido pelo `SHA256SUMS.txt`).

> Na primeira execução o Windows SmartScreen pode avisar "editor desconhecido", porque o executável não tem assinatura digital. Clique em **Mais informações → Executar assim mesmo**.

## Recursos

- **Visual moderno (Fluent / Windows 11)** — barra de título própria com **Mica**, tema claro/escuro
  (ou seguindo o Windows), cor de destaque configurável, navegação lateral, chips de filtro e
  opções de pesquisa dentro da caixa (Aa · ab · á · caminho · .*).
- **Janela principal (estilo Everything)** — lista virtual com milhões de itens, ordenação por coluna,
  favoritos, arrastar para o Explorer, exportar CSV e resultados que se atualizam sozinhos.
- **Pesquisa rápida (estilo Spotlight)** — `Alt+Espaço` em qualquer lugar: barra com **vidro acrílico**,
  "Melhor resultado" + grupos por tipo, pré-visualização, **calculadora**, **pesquisa na web**, **recentes**,
  **aprendizado com o uso** e `Ctrl+1…9` para abrir direto.
- **Configurações** (estilo app Configurações do Windows 11), tudo salvo na hora: atalho, posição, tamanho,
  efeito de fundo, categorias, recursos inteligentes, aparência, unidades, pastas excluídas e inicialização.
- **Atualização automática** e tela de **Novidades** (o `CHANGELOG.md` vai embutido no app).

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

Requer o **.NET 8 SDK** (ou Visual Studio 2022 17.8+ com ".NET desktop development").

```powershell
build.cmd                                    # compila e abre o SearchPC
dotnet test                                  # testes do núcleo (rodam até no Linux)
build-installer.cmd 1.0.0                    # gera dist\SearchPC-Setup-1.0.0.exe, o ZIP portátil e SHA256SUMS.txt
```

O instalador usa o [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`).

Para o modo NTFS instantâneo, abra pelo atalho **SearchPC (administrador)** ou use
**Ajustes → Indexação → Reiniciar como administrador**.

## Publicar uma versão

1. Adicione a seção da versão no topo do [CHANGELOG.md](CHANGELOG.md) (vira o texto da release e a tela de Novidades).
2. Crie e envie a tag:
   ```powershell
   git tag v1.0.1
   git push origin v1.0.1
   ```
3. O GitHub Actions ([release.yml](.github/workflows/release.yml)) roda os testes, gera o instalador, o ZIP
   portátil e o `SHA256SUMS.txt` e publica a release. Quem já usa o SearchPC recebe o aviso de atualização.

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
installer/SearchPC.iss       instalador (Inno Setup)
.github/workflows/          build + testes a cada push · release ao criar uma tag v*.*.*
src/SearchPC.App/           WPF
  Themes/Controls.xaml        estilos Fluent feitos à mão (sem pacotes externos)
  Services/ThemeManager.cs    paleta claro/escuro + cor de destaque (troca em tempo real)
  Services/WindowEffects.cs   Mica/Acrílico/cantos arredondados via DWM (Windows 11)
  MainWindow                  janela principal (Everything)
  SpotlightWindow             pesquisa rápida (Spotlight)
  Views/SettingsPage          configurações · Views/SyntaxPage  referência da sintaxe
  Services/UpdateService.cs   atualização automática pelas releases do GitHub (SHA-256 conferido)
  Views/UpdateWindows.cs      janelas "Nova versão disponível" e "Novidades"
tests/SearchPC.Tests/       xUnit: sintaxe, ordenação, USN, persistência, varredura, desempenho
```

## Próximos passos possíveis

- Serviço do Windows (como o "Everything Service") para ter o modo NTFS sem rodar a UI como admin.
- Leitura direta dos registros da MFT para tamanhos/datas sem o passo por pasta.
- Pesquisa no conteúdo dos arquivos (`content:`), servidor HTTP/ETP, histórico de pesquisas.

## Licença

MIT — veja [LICENSE](LICENSE). Projeto independente, sem vínculo com a voidtools (Everything) ou a Apple (Spotlight).
