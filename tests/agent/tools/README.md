# tests/agent tools

面向真实 Discord 测试服的 E2E 辅助脚本。当前不是测试运行器，只是「读环境 / 登录 / 输出」的工具集。

## 准备

```bash
cd tests/agent
npm install
cp .env.example .env   # 填写 AGENT_BOT_TOKEN / TEST_GUILD / AGENT_SANDBOX_CATEGORY_ID
```

需要 Node.js >= 22。走代理时设置 `HTTPS_PROXY` / `HTTP_PROXY`，脚本会同时为 REST 和 WebSocket 配置代理。

## 脚本

### `guild:overview`

```bash
npm run guild:overview
```

抓取测试服的频道、角色与活跃线程，写入 `guild/guild.md`。该文件是生成物，已被 `.gitignore` 忽略。

可选参数：

```bash
node tools/guild-overview.mjs --guild <id> --out <path> --max-threads 5
node tools/guild-overview.mjs --stdout
```

## 约定

- 所有脚本都通过 `withGuild()` 登录与退出，不要长期持有 Client。
- 测试资源只创建在 `AGENT_SANDBOX_CATEGORY_ID` 下，不要碰生产分类。
- Token 只放在本地 `.env`，不要写进脚本或提交。
