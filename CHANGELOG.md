# Novidades do SearchPC

<!--
  Este arquivo é a fonte das notas de versão:
  - vai embutido no app (Configurações › Sobre › Novidades e aviso depois de atualizar);
  - o workflow de release usa a seção da versão como texto da release no GitHub,
    que também aparece na janela de atualização automática.
  Formato: "## x.y.z — data", seguido de seções "### …" e itens "- …".
-->

## 1.1.3 — 15/12/2026

### Visual
- **Transparência ajustável**: novo controle em Ajustes › Aparência (0–100%) para a janela principal, a pesquisa rápida e as notificações. O padrão ficou bem mais transparente.
- A área de conteúdo, os cartões e a caixa de pesquisa acompanham a transparência escolhida.
- O efeito padrão da janela principal passa a ser **Acrílico**, que mostra o que está atrás (o Mica só tinge com o papel de parede).

## 1.1.2 — 15/12/2026

### Visual
- **Mais transparência**: a janela principal agora mostra de fato o efeito Mica/acrílico (antes um fundo opaco podia ficar por cima), com véu e camadas mais leves.
- Pesquisa rápida com vidro mais transparente.
- Notificações com vidro acrílico e cantos arredondados do sistema (Windows 11 e macOS).

## 1.1.1 — 15/12/2026

### Correções
- As notificações voltam a aparecer no canto da tela, em vez de surgirem soltas no topo.
- No Windows, o botão de tema da barra de título não fica mais colado nos botões de minimizar, maximizar e fechar.

## 1.1.0 — 14/12/2026

### Linux e macOS
- **O SearchPC agora roda em Linux e macOS**, além do Windows: a interface foi refeita em **Avalonia**, com o mesmo visual (tema claro/escuro, cor de destaque, Mica/vidro onde o sistema permite).
- **Linux**: pacote `.tar.gz` com `install.sh` (sem `sudo`), atalho no menu, ícone na bandeja e atalho global no X11. No Wayland, use um atalho do sistema para `searchpc --spotlight`.
- **macOS**: `SearchPC.app` para Apple Silicon e Intel, na barra de menus, com atalho global (`Option+Espaço`) e `Cmd` no lugar de `Ctrl`.
- Pesquisa diferencia maiúsculas no nome dos arquivos quando o sistema de arquivos também diferencia (Linux).

### Indexação
- **Dá para pesquisar enquanto indexa**: na primeira varredura os resultados aparecem em segundos, sem esperar o disco inteiro.
- Varredura mais rápida: as pastas são lidas continuamente por várias threads, sem esperar a pasta mais lenta de cada lote.
- No Linux, sistemas de arquivos virtuais, de rede, FUSE e os discos do Windows no WSL (`/mnt/c`) não são varridos.

## 1.0.1 — 26/11/2026

### Indexação
- **Sem reindexar tudo ao abrir**: no modo sem administrador, o SearchPC usa o índice salvo na hora e só aplica o que mudou no disco (arquivos novos, apagados, renomeados ou alterados).
- Quando o Windows perde eventos de mudança, a unidade é conferida no lugar em vez de ser varrida do zero.

### Desempenho
- **Uso de memória cerca de 3× menor**: nomes repetidos compartilham memória, estruturas internas mais enxutas e a memória temporária da indexação é devolvida ao Windows.

## 1.0.0 — 20/10/2026

### Pesquisa instantânea (estilo Everything)
- **Leitura direta da MFT do NTFS** quando executado como administrador: milhões de arquivos indexados em segundos, com o **USN Journal** acompanhando criações, exclusões e renomeações em tempo real.
- **Modo sem administrador**: varredura paralela das pastas + monitoramento, para qualquer unidade (FAT, exFAT, ReFS, rede).
- **Índice salvo em disco**: o SearchPC abre na hora e, no NTFS, só lê o que mudou desde o último fechamento.
- **Sintaxe do Everything**: `|` (OU), `!` (NÃO), `< >`, curingas, `ext:`, `size:`, `dm:`/`dc:` (com datas em português, como `dm:hoje` e `dm:10/03/2024`), `parent:`, `inpath:`, `regex:`, macros `audio:` `video:` `pic:` `doc:` `zip:` `exe:` `code:`.
- A pesquisa **ignora acentos** por padrão: `acao` encontra `ação`.

### Pesquisa rápida (estilo Spotlight)
- **Alt+Espaço** em qualquer lugar abre uma barra flutuante com vidro acrílico (Windows 11).
- **Melhor resultado** e grupos por tipo, com pré-visualização (miniatura, tamanho e datas).
- **Calculadora** (`15% de 300`, `200 + 10%`, `sqrt(81)`), **pesquisa na web**, **recentes** e **aprendizado com o uso**.
- `Ctrl+1…9` abre direto, `Ctrl+Enter` mostra na pasta, `Tab` leva a pesquisa para a janela principal.

### Visual e configurações
- Visual **Fluent / Windows 11**: Mica, tema claro/escuro, cor de destaque, navegação lateral e chips de filtro.
- **Configurações** completas do Spotlight (atalho, posição, tamanho, efeito de fundo, categorias, recursos inteligentes), aparência, indexação e inicialização com o Windows.
- **Atualização automática** pelas releases do GitHub e esta tela de **Novidades**.
