# 정착지 공유 서버

모드 이용자들의 정착지 최신본을 보관하는 Cloudflare Worker입니다. 구조와 이유는 [설계 문서](../docs/server-design.md)에 있습니다.

Node.js 22.19 이상이 필요합니다. 아래 명령은 모두 이 폴더에서 실행합니다.

```powershell
npm ci
```

## 시험

Cloudflare의 로컬 엔진에서 실제 Worker를 돌립니다. 계정이 필요 없고 인터넷에 공개되지 않습니다.

```powershell
npm test
```

게임과 함께 시험하려면 `npm run dev`로 서버를 띄우고, SelfTest 빌드를 `-ncserver=http://127.0.0.1:8787`로 실행합니다. SelfTest 빌드는 이 옵션이 없으면 어떤 서버에도 연결하지 않습니다.

## 배포

운영 중인 서버는 `https://neighbor-colonies.rimneighbors.workers.dev`입니다. 코드를 고친 뒤에는 `npm test`를 통과시키고 다음을 실행합니다.

```powershell
npx wrangler deploy
```

주소는 모드의 `SharingClient.cs`에 들어 있습니다. 이미 나간 모드와 맞지 않게 API를 바꿀 때는 `/v3`처럼 새 경로를 추가합니다.

처음부터 새로 만들 때는 Cloudflare 계정이 필요하고, 순서는 다음과 같습니다.

1. `npx wrangler login`
2. `npx wrangler kv namespace create COLONIES`를 실행하고, 나온 `id`를 `wrangler.jsonc`에 넣습니다.
3. 계정에 `workers.dev` 이름이 없으면 대시보드에서 먼저 정합니다. 계정 전체에 쓰이고 주소에 그대로 보입니다.
4. `npx wrangler deploy`를 실행합니다. 새로 만든 주소는 보안 인증서가 발급될 때까지 몇 분 동안 연결되지 않을 수 있습니다.

## 신고가 들어왔을 때

차단 확인 창에 나오는 작성자 ID(32자)를 받습니다. 먼저 그 사람의 정착지를 찾습니다. 결과에서 `author`가 같은 항목의 `name`이 키입니다.

```powershell
npx wrangler kv key list --binding COLONIES --remote
```

정착지를 지웁니다.

```powershell
npx wrangler kv key delete "p/정착지ID" --binding COLONIES --remote
```

다시 올리지 못하게 하려면 작성자 ID를 `BANNED`에 넣습니다. 여러 명이면 쉼표로 잇습니다. 새 값이 예전 값을 통째로 바꿉니다.

```powershell
npx wrangler secret put BANNED
```