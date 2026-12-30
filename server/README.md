# 정착지 공유 서버

모드 이용자들의 정착지 최신본을 보관하는 Cloudflare Worker입니다. 동작 방식은 [서버 공유 방식](../docs/server-design.md)에 있습니다.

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

## 직접 운영하기

Cloudflare 계정이 필요합니다.

1. `npx wrangler login`
2. `npx wrangler d1 create neighbor-colonies`를 실행하고, 나온 `database_id`를 `wrangler.jsonc`에 넣습니다.
3. `npx wrangler d1 migrations apply DB --remote`로 표를 만듭니다.
4. `npx wrangler deploy`를 실행하고, 나온 주소를 모드의 `SharingClient.cs`에 넣어 빌드합니다.
