# Teleporte, conciliação do lote e registro de interações

Três melhorias de sincronização entre os jogos (cada jogador roda o seu). Nada foi removido; o que já existia continua.

## 1. Conciliação incremental do lote

**Por que o modo Compra/Construção "conserta" tudo:** ao sair dele o app exporta o lote inteiro (`MP_LOT_EXPORT`) e os outros jogos
importam (`MP_LOT_IMPORT`). Todos os objetos são recriados, então pratos, bandejas e posições voltam a ser iguais, mas o jogo congela
alguns segundos.

**O que faz agora, sem importar o lote:**

1. O dono do Sim lê o que está em volta dele (raio de 5 m) com `MP_LOT_NEAR` (mod). Primeiro os *adereços* (o que está num slot de
   outro objeto, ou é objeto de cozinha/comida), depois o resto. Cada item usa o mesmo formato do arrastar objetos.
2. O app manda esse resumo ao relay (`recon`) só quando mudou desde a última vez: 1,2 s, 4 s e 9 s depois de cada ação nova do Sim, e na
   hora quando outro jogo avisa que a cópia não achou o objeto (`reconreq`).
3. Os outros jogos aplicam cada item com `MP_RECONCILE`: movem o objeto do mesmo tipo mais próximo, ou criam o adereço que falta a
   partir da chave do catálogo. Móvel só é movido, nunca criado. Portas, janelas, escadas, cercas, plantas, veículos e marcadores
   ficam de fora.

Arquivos: `SimsOnlineServerHostMod/ServerHostMain.cs` (`MP_LOT_NEAR`, `MP_RECONCILE`), `tools/SimsOnlineApp/PlayerLink.cs`
(`SyncReconcileAsync`, `ApplyReconcileAsync`), `tools/SimsOnlineApp/Relay.cs` (`recon`, `reconreq`).

**Como testar (HOST e CLIENTE):** com os dois jogos abertos, mande o Sim do cliente cozinhar/comer e veja se o prato aparece no host
sem cancelar a ação. No log do app aparece `conciliar lote: N objetos perto de …` no dono e `conciliar lote (de …): X movidos, Y
criados …` no outro. Mova uma bandeja de lugar e repita.

Limite conhecido: só sincroniza posição e existência. O conteúdo de um prato (a comida dentro) segue pelas receitas de cozinha já
existentes.

## 2. Teleporte do `testingcheatsenabled`

O jogo executa a interação `Terrain.TeleportMeHere`, que chama `Terrain.Teleport(...)`: move o Sim num passo, sem rota. Os outros
jogos recebiam um "ir até o ponto" e a cópia andava (ou ficava onde estava, se o ponto era perto).

Agora: quando a interação de teleporte termina, o dono lê a posição final e manda `tp`; a cópia tem a fila limpa (`MP_CLEAR`) e vai
direto para o ponto (`MP_SET_POSITION`). Um salto de mais de 20 m entre duas leituras também vale como teleporte. O `go` do
próprio teleporte é ignorado, e a posição do dono na cópia é atualizada junto, para o fluxo de posição não puxar de volta.

Arquivos: `PlayerLink.cs` (`SendTeleportAsync`, `ApplyTeleportAsync`, `IsTeleport`), `Relay.cs` (`tp`).

**Como testar:** com `testingcheatsenabled true` em cada jogo, Shift+clique no chão → "Teleport Me Here" com o Sim de um jogador e veja
o outro jogo: a cópia aparece no ponto sem andar. Repita com o cliente e com o host. No log: `teleporte de … → avisar os outros jogos`
e `teleporte de … → copiar em …: ok`.

## 3. Registro central de interações

O diário `MP_LIFE` agora guarda `seq:desc:Q|S|E:id:tipo:cancelada:alvo:ms` (alvo = `Tipo@id` do objeto; ms = quanto tempo rodou). O app
escreve uma linha `[interação]` por evento no log (na fila / começou / terminou / CANCELADA) e uma linha `[divergência]` quando o
dono e a cópia fazem ações diferentes por 8 s seguidos (fora andar e reações), com os dois nomes.

Arquivos: `ServerHostMain.cs` (`LifeNote`, `LifeTargetText`), `PlayerLink.cs` (`SyncLifeAsync`, `CorrectPuppetsAsync`).

**Como ler:** `%LOCALAPPDATA%\SimsOnline\logs\app-*.log`, procure `[interação]` e `[divergência]`.

Ainda não cobre: nome do clipe de animação e interações com vários Sims em uma só linha (fica para depois).
