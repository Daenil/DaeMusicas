# DaeMusicas

Player de músicas para live: programa leve que fica na bandeja do Windows, overlay para o OBS, API local para controle (por exemplo, por um plugin de Stream Deck) e pedidos pelo chat via Mix It Up.

## Começando

1. Compile e instale (veja [Compilar e instalar](#compilar-e-instalar)) e abra o **DaeMusicas** pelo atalho.
2. Arraste músicas ou pastas para a janela (MP3, WAV, FLAC, M4A, MP4, AAC, OGG, AIFF; de vídeos MP4 toca só o áudio). Os arquivos não são copiados nem alterados; se você mover um arquivo, adicione de novo.
3. Dê um duplo clique em uma música para tocar.
4. Em **Configurações**, escolha as saídas de áudio e, se quiser, marque *Iniciar junto com o Windows*.

Fechar a janela deixa o programa na bandeja. Para encerrar, clique com o botão direito no ícone roxo e escolha **Sair**.

Cada playlist toca sozinha: a fila nunca mistura músicas de playlists diferentes. Clique com o botão direito em uma playlist ou música para ver as opções (renomear, trocar capa, mover etc.).

## Equalizador de volume

Em **Configurações**, o interruptor **Equalizador de volume** faz todas as músicas tocarem com o mesmo volume médio (-21 LUFS). Cada música é analisada uma única vez, em segundo plano; os arquivos não são alterados. As músicas altas ficam mais baixas, então talvez você precise aumentar o volume geral.

## SIMP: pedidos do chat pelo YouTube

O botão **SIMP** fica acima das playlists. Com ele ativo, o chat pede músicas por nome ou link; o áudio toca direto do YouTube, só na memória (nada é salvo em disco). Na própria tela ficam a fila, quem pediu, a duração máxima, o limite por pessoa, o **rádio** (repete pedidos antigos quando a fila esvazia), o **som ao adicionar** e o **som de fila vazia** (cada um com seu interruptor) e os banidos. A busca da tela mostra sugestões enquanto você digita. No Stream Deck, o SIMP aparece na ação **Trocar de playlist**.

Usar o áudio fora do player oficial contraria os termos de uso do YouTube, e mudanças no site podem quebrar a reprodução até a biblioteca YoutubeExplode ser atualizada.

### Comandos no Mix It Up

Um comando de chat para cada linha, com as ações **Web Request** (`POST`, resposta **Plain Text**) e **Chat** com `$webrequestresult`. O endereço começa com `http://127.0.0.1:47800/api/simp/`.

| Comando | Fim do endereço | Corpo |
|---|---|---|
| `%s` | `pedir?user=$username` | `$allargs` |
| `%skip` | `pular?user=$username` | |
| `%trocar` | `trocar?user=$username` | |
| `%atual` | `atual?user=$username` | |
| `%lista` | `lista?user=$username` | |
| `%ban` (só streamer) | `banir?user=$username` | `$allargs` |
| `%unban` (só streamer) | `desbanir?user=$username` | `$allargs` |

Os preços em Reias são o requisito **Currency** de cada comando. Para devolver quando o pedido é recusado, adicione uma ação **Conditional** (`$webrequestresult` contém `ERRO:`) com uma ação **Consumable** que devolve o mesmo valor.

## API local

Com o programa aberto, controles externos usam `http://127.0.0.1:47800` (só neste computador):

- `POST /api/command/{playpause|next|previous|random|volumeup|volumedown|mute|shuffle|repeat|stop|radio}` (`radio` liga ou desliga o rádio do SIMP)
- `POST /api/command/track?id=...` e `POST /api/command/playlist?playlist=...`
- `GET /api/state`, `GET /api/library`, `GET /api/cover/{id}` e o WebSocket `/ws`

## OBS

Fontes → **+** → **Navegador**, URL `http://127.0.0.1:47800/overlay`, largura 1920 e altura 1080.

- A aparência (posição, cores, tamanho, tempo na tela) é ajustada em **Configurações** e muda na hora. O botão **Testar overlay** mostra o cartão.
- Para o som sair pelo overlay, marque **Overlay do OBS** em *Saída de áudio* e, nas propriedades da fonte, marque **Controlar áudio via OBS**.
- Use uma única fonte do overlay (adicione a mesma em várias cenas com "Adicionar existente"), para o som não tocar em dobro.

## Mix It Up: pedir música com item do inventário

O DaeMusicas não precisa saber nada sobre o inventário: o Mix It Up cobra o item e avisa o DaeMusicas.

**Se o item é permanente** (comprado uma vez e guardado, com uma ação *Consumable* que o devolve a cada uso, como no comando `!radio`): mantenha o requisito e essa ação como estão, e use só os passos 2 e 4 abaixo, sem a condição de devolução.

Crie um **comando de chat** (por exemplo `!musica`):

1. Em **Requisitos de uso** (*Usage Requirements*) → **Inventory**: escolha o inventário e o item, quantidade `1`. O Mix It Up desconta o item quando o comando roda.
2. Ação **Web Request**:
   - Método: `POST`
   - URL: `http://127.0.0.1:47800/api/mixitup/play`
   - Corpo (*Body*): `$allargs`
   - Resposta: **Plain Text** (fica em `$webrequestresult`)
3. Ação **Conditional**: `$webrequestresult` **não contém** (`<> Contain`) `Tocando`. Dentro dela:
   - Ação **Consumable**: *Add to user*, o mesmo item, quantidade `1` (devolve o item)
   - Ação **Chat**: `@$username não achei essa música, devolvi seu item!`
4. Ação **Chat** (opcional), fora da condição: `$webrequestresult`

Quem assiste pode pedir por parte do nome (`!musica bohemian`) ou pelo número na lista (`!musica 3`). Acentos e maiúsculas não importam. A busca é só na playlist que está tocando.

Para um comando `!tocando`: Web Request `GET http://127.0.0.1:47800/api/mixitup/atual` e uma ação de chat com `$webrequestresult`.

Referências: [Web Request](https://wiki.mixitupapp.com/actions/web-request-action), [Conditional](https://wiki.mixitupapp.com/actions/conditional-action), [Consumable](https://wiki.mixitupapp.com/actions/consumable-action), [identificadores](https://wiki.mixitupapp.com/special-identifiers).

## Capas

A ordem é: imagem embutida no arquivo, iTunes, Deezer e, por último, a miniatura do primeiro resultado do YouTube para o nome do arquivo. Para trocar: botão direito na música → **Escolher capa na internet…** ou **Usar imagem do computador…**. Com a busca ligada, o nome do arquivo é enviado a esses serviços.

A pesquisa de imagens do Google ficou de fora: ela bloqueia buscas automáticas com frequência.

## Onde ficam os dados

`%APPDATA%\DaeMusicas`: `library.json` (playlists e configurações), `covers\` e `daemusicas.log`.

## Compilar e instalar

Precisa do Windows 10 ou 11 e do SDK do .NET 7 (ou mais novo) com o runtime 7 do Desktop e do ASP.NET Core.

```powershell
powershell -ExecutionPolicy Bypass -File tools\install.ps1
```

Instala o programa em `%LOCALAPPDATA%\Programs\DaeMusicas` e cria os atalhos. Não atualiza com música tocando (use `-Force`). Para só compilar, use `tools\build.ps1`.

## Créditos

A logo "Simp." usa a fonte [Syne](https://fonts.google.com/specimen/Syne), sob a SIL Open Font License 1.1.
