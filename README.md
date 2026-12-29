# Renatus

> Yet another open-source Minecraft 3rd-party Skin Server. Based on [Yggdrasil API](https://yushijinhun.github.io/authlib-injector/zh/Home.html).

## 前情提要

这个项目是因为各种原因需要一堆客制化的皮肤站功能，但是 blessingskin 是 PHP 写的我~~搞不会~~，所以这个项目就这么稀里糊涂地诞生了。

最开始肝了两天，用 AI 糊了一个差不多的，在此感谢 Codex 的两次重置和 OpenCode 剩下的额度。有一些功能和思路参考了 Blessing Skin，也在这里先说声感谢。

后来越写越多，原来的 README 已经有点跟不上代码了，所以这次把怎么跑、怎么配这些东西补一下。bug 会慢慢修，我不是那种纯 vibe coding 选手，写出来的代码还是会审核的。不用担心我跑路。

## 现在有什么

账号注册、邮箱验证码、登录、角色管理、皮肤和披风上传、材质库和收藏，以及用户、角色、材质、站点和公告的管理页面。

Minecraft 登录走 Yggdrasil，可以配合 authlib-injector 使用；另外也有 Union 联合皮肤站和 Yggdrasil Connect 的接入功能。这两个默认关闭，普通皮肤站先不折腾也能用。

## 架构

后端是 ASP.NET Core 8，前端现在是 Vue 3 + TypeScript + Vite，组件用 PrimeVue。原来的 Blazor SSR 已经换掉了。

~~历史又往前走了一点~~

前后端代码分开，但部署时还是可以放在一起：构建 Host 会顺手构建前端，把静态文件放进 `wwwroot`，最后由 Host 一起提供页面和 API。

- `Renatus.Host`：API、认证、邮件、数据库迁移和静态文件托管。
- `Renatus.Data`：实体、DTO 和配置模型。
- `Renatus.Front`：前端，作为 Git 子模块放在这里，开发说明见 [前端 README](Renatus.Front/README.md)。

PostgreSQL 和 Redis 都要有。前者存账号、角色、材质和站点配置，后者存缓存、一次性密码会话、验证码和进服验证记录。材质目前是以 Base64 PNG 存在数据库里的，备份的时候别只惦记着图片目录。

接口文档在 `/scalar`，仅 `Development` 环境开放。网页使用的 Bearer JWT、传统 Yggdrasil 令牌和 Connect 令牌各有自己的用途，接 API 的时候别混着用。

## 先跑起来

### 拉代码

```sh
git clone --recurse-submodules https://github.com/stevesensei/Renatus.git
cd Renatus
```

已经拉过但前端目录是空的，就补一条：

```sh
git submodule update --init --recursive
```

前端子模块的远程地址目前是 SSH，需要 GitHub SSH 访问能力；没配置的话，可以在本地换成 HTTPS 再更新：

```sh
git config submodule.Renatus.Front.url https://github.com/stevesensei/Renatus.Frontend.git
git submodule update --init --recursive
```

### 准备配置

把 [appsettings.TEMPLATE.json5](Renatus.Host/appsettings.TEMPLATE.json5) 复制成同目录下的 `appsettings.json`，再填写配置。模板里已经按项加了注释，下面也会展开几个容易卡住的地方。

模板虽然叫 `.json5`，内容使用的是 ASP.NET Core 能读取的带注释 JSON。复制后保留注释就行，别加单引号、无引号键名之类的其他 JSON5 写法。程序不会直接读取模板，而且启动时一定要有 `appsettings.json`，只配环境变量也不能省掉这个文件。

先把这些填对：

- `ConnectionStrings.Default`、`ConnectionStrings.Redis`：能连接的 PostgreSQL 和 Redis。
- `Auth.JwtSigningKey`：自己生成的随机密钥，至少 32 字节；不要拿模板里的开发密钥上线。
- `Site.PublicBaseUrl`：用户实际访问本站的地址，本地可用 `http://localhost:5294`，部署时填写自己的 HTTPS 域名。
- `Smtp`：注册需要收验证码，不配置邮件服务的话，页面能打开，注册还是过不去。
- `Auth.RegistrationEmailDomains`：模板默认只允许三个黑龙江大学邮箱域名。给其他人用的话，记得调整或关闭，同时改一下登录页公告。

**有一件事要先说清楚：并不是所有配置都靠改文件生效。**

| 配置节 | 从哪里读取、怎么修改 |
| --- | --- |
| `ConnectionStrings`、`Auth`、`Smtp`、`Logging`、`AllowedHosts` | 文件或环境变量配置；修改后重启应用。 |
| `Site`、`LoginAnnouncement`、`SiteAnnouncement`、`Yggdrasil`、`Union` | 对应数据库配置记录不存在时，从文件初始化。之后以数据库为准，通过管理页面或管理 API 修改。 |
| `YggdrasilConnect` | 同样先初始化到数据库；运行时在启动时加载，管理端保存后还需要重启。 |

环境变量用双下划线表示层级，例如 `Auth__JwtSigningKey`、`Smtp__Password`。它们不会覆盖数据库里已经存在的站点配置。`appsettings.Development.json` 也可能覆盖同名文件配置，排查的时候可以看一眼。

### 本地运行

需要 .NET 8 SDK（`global.json` 指定 8.0.424，允许后续 minor）、Node.js 24 和 pnpm 11.7.0，以及已经准备好的 PostgreSQL、Redis。

```sh
npm install -g pnpm@11.7.0
dotnet build Renatus.Host/Renatus.Host.csproj
dotnet run --no-build --project Renatus.Host --launch-profile http
```

打开 `http://localhost:5294` 就是网站，`http://localhost:5294/scalar` 是接口文档。构建时会自动安装前端依赖并构建，不需要另外开 Vite 才能看到页面。要单独开发前端，再看前端 README。

这里直接构建 `.csproj`，不要用 `dotnet build Renatus.slnx`，项目固定的 SDK 还读不懂这个新解决方案格式。已经有前端构建产物、只想重编后端时，可以加 `-p:BuildFrontend=false`。

### Docker

现在仓库里的 Compose 已经包含应用、PostgreSQL 16 和 Redis 7，不需要再手动起另外两个服务。先准备好上面的 `appsettings.json`，再在仓库根目录创建 `.env`，例如：

```dotenv
POSTGRES_DB=renatus
POSTGRES_USER=renatus
POSTGRES_PASSWORD=replace-with-your-postgres-password
REDIS_PASSWORD=replace-with-your-redis-password
AUTH_JWT_SIGNING_KEY=replace-with-your-own-random-key-at-least-32-bytes
SITE_PUBLIC_BASE_URL=https://skin.example.com
```

这些都是占位值，要换成自己的。Compose 已经通过环境变量覆盖数据库连接、JWT 密钥和站点初始化地址，容器里的数据库主机名分别是 `postgres`、`redis`，不是 `localhost`。SMTP 等其他选项仍需要填写配置文件，或自行添加到 Compose 的 `environment`。

```sh
docker compose up --build -d
docker compose logs -f renatus.host
```

默认映射 `5294:8080`，本机访问 `http://localhost:5294`。如果按上面的例子填写了 HTTPS 域名，还需要把域名反向代理到这个端口并配置证书。`Site.PublicBaseUrl` 只负责生成链接，不会自动开 HTTPS，也不会申请证书。

PostgreSQL 和 Redis 使用命名卷保存数据，升级时要保留并备份。当前 Dockerfile 会把本地 `appsettings.json` 一起带进镜像；私有配置和镜像都别随手公开。单纯改 `.env` 重启已有数据库，也不会替你修改 PostgreSQL 中已经设置好的账号密码。

### 第一次启动

启动会自动执行数据库迁移。数据库此前没有已应用迁移且用户表为空时，会创建演示账号 `test` / `password` 和角色 `TestPlayer`。上线前请处理这个账号。

演示账号是普通 `Player`，不是管理员，目前也没有默认管理员密码。要进管理页面，需要在数据库中把自己的用户角色设为 `Admin`，然后重新登录获取新令牌。不要把演示账号当成管理入口一直留着。

## 几个容易配懵的地方

### 数据库和 Redis

下面是本地服务的写法，合并到配置文件对应的节里：

```json
"ConnectionStrings": {
  "Default": "Host=127.0.0.1;Port=5432;Database=renatus;Username=renatus;Password=replace-me",
  "Redis": "127.0.0.1:6379,password=replace-me,defaultDatabase=1"
}
```

Redis 没有密码就把整个 `password=...` 去掉，不是保留占位文字。`defaultDatabase=1` 表示使用逻辑库 1；多个站点共用 Redis 时，记得规划隔离。数据库账号需要有执行迁移的权限，因为迁移是在启动时跑的。

### 公网地址、登录地址和材质域名

假设网站部署在 `https://skin.example.com`，初始化时设置：

```json
"Site": {
  "PublicBaseUrl": "https://skin.example.com"
}
```

这只是配置片段，保留 `Site` 里的其他字段。已经启动过的话，到管理端修改站点地址。填写站点根地址，不要在后面加 `/api/yggdrasil` 或 `/login`。

对应的 authlib-injector 认证服务器地址就是 `https://skin.example.com/api/yggdrasil`。程序会从站点地址推导 Yggdrasil 的主页、注册链接、材质 URL 和本地域名白名单；模板中的 `Yggdrasil.PublicBaseUrl`、`HomepageUrl`、`RegisterUrl`、`SkinDomains` 不用手填，填了也会被推导值替换。Union 开启后会额外合并联盟站点的材质域名。

### JWT 和 PEM 私钥

`Auth.JwtSigningKey` 是网页 API 的 HMAC 密钥，填随机字符串即可，例如用 OpenSSL 生成后再粘进去：

```sh
openssl rand -base64 48
```

Yggdrasil 的令牌签名私钥和材质签名私钥则是两把独立的 RSA 私钥。现在留空会自动生成并写入数据库，重启后会继续使用，不需要为了第一次运行手搓一段 PEM。Union OAuth 和 Connect 的私钥也是这样，备份数据库时要一起保留。

确实需要导入已有 RSA 私钥时，可以在**对应配置首次写入数据库之前**填写 PEM。生成新的 PKCS#8 私钥可以用：

```sh
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out signing-private.pem
```

JSON 中的多行内容要写成 `\n`，格式类似下面这样，省略号需要换成真实私钥正文：

```json
"SigningPrivateKeyPem": "-----BEGIN PRIVATE KEY-----\n...\n-----END PRIVATE KEY-----"
```

填的是文件内容，不是文件路径。不要把同一把私钥复制到所有字段里，也不要把私钥贴到公开 issue。已经初始化过再改模板不会替换数据库里的密钥；更换实际使用的密钥会影响旧令牌或签名，操作前先备份。

### SMTP 和注册验证码

以腾讯云邮件推送为例：

```json
"Smtp": {
  "Host": "smtp.qcloudmail.com",
  "Port": 465,
  "Username": "noreply@example.com",
  "Password": "replace-with-smtp-password",
  "FromEmail": "noreply@example.com",
  "FromName": "我的皮肤站"
}
```

发信域名和地址要先在邮件服务商那边配置好。这里的 `Username` 是发信地址，`Password` 是 SMTP 密码，不是云账号登录密码；其他服务商按各自提供的服务器、账号和授权码填写。

当前邮件代码使用 MailKit 的 `Auto` 模式：465 使用连接即 TLS，其他端口会按服务端能力尝试 STARTTLS。旧模板里的 `Smtp.Security` 目前没有绑定到代码，填写 `StartTls` 也不会强制切换模式，所以这里不再保留这个配置项。

`Auth.RegistrationVerification` 控制验证码有效期、同邮箱重发间隔、IP 请求窗口和次数、验证码最多错误次数，所有值都必须大于 0。当前注册必须验证邮箱，没有通过 `Enabled: false` 跳过验证码的开关。自定义邮件内容可以看 [邮件模板说明](Renatus.Host/MailTemplates/README.md)。

### 注册邮箱域名限制

在 `Auth` 节里配置，向所有邮箱开放的写法是：

```json
"RegistrationEmailDomains": {
  "Enabled": false,
  "Mode": "Whitelist",
  "Domains": []
}
```

只允许指定邮箱的话，改成下面这样：

```json
"RegistrationEmailDomains": {
  "Enabled": true,
  "Mode": "Whitelist",
  "Domains": ["example.com", "students.example.com"]
}
```

`Blacklist` 则是禁止列表里的域名。域名精确匹配、忽略大小写，可带或不带 `@`，不会自动包含子域名。空白名单会禁止所有注册，空黑名单则不限制。限制用于注册和新邮箱验证，不影响已有用户登录；修改配置后重启生效，关闭域名限制也不会关闭验证码。

### Union 联合皮肤站

不接联盟就保持 `Enabled: false`。要接入的话，先取得联盟分配的成员编号和密钥，初始化配置例如：

```json
"Union": {
  "Enabled": true,
  "ApiRoot": "https://skin.mualliance.ltd/api/union",
  "MemberCode": "your-member-code",
  "MemberKey": "replace-with-member-key",
  "RequestTimeoutSeconds": 5,
  "OAuth2Enabled": false,
  "OAuth2SigningPrivateKeyPem": "",
  "OAuth2ConsentPath": "/oauth/union/consent",
  "OAuth2InteractionTtlSeconds": 600
}
```

`ApiRoot` 填联盟中心的 API 根地址，`MemberCode`、`MemberKey` 填中心提供的真实值。不要把别人的站点地址和密钥拼在一起试。已经初始化过就通过管理端修改；环境变量 `Union__MemberKey` 也只参与配置记录的首次初始化。

Union OAuth 是单独的功能开关，确认需要后再开。联盟下发的材质私钥会保存在 `union-state`，与本站 Yggdrasil 令牌私钥分开；关闭 Union 后会恢复本站自己的材质签名密钥。

这里的 OAuth 是成员侧功能：本站用户可用 Renatus 账号登录支持 Union OAuth 的其他应用。它不提供“使用 MUA 账号登录 Renatus”，也不需要应用侧的 Client ID/Client Secret。开启管理端的“启用联盟网页登录”前，需完成联盟成员接入，配置成员密钥与正确的站点公开地址。

联盟中心使用 `/api/union/member/oauth2` 获取本站签名公钥，通过 `/api/union/member/oauth2/grant` 发起授权。用户会跳转到 `/oauth/union/consent?interaction=...`，未登录时先登录本站，再返回授权页选择允许或拒绝。旧地址 `/union/oauth/consent` 保留兼容。授权完成后只跳回已配置的联盟中心；中心暂时不可用时可在请求有效期内重试，成功或拒绝后不可重复使用。切换联盟中心后需重新发起授权。

签名私钥由本站自动生成并持久化，不能用联盟共享材质私钥替代。本次更新前已发起的短期授权请求需重新发起。协议回归测试见 `Renatus.Tests/README.md`。

### Yggdrasil Connect

普通 authlib-injector 登录不需要开启它。要让支持 Connect 的客户端走 OpenID Connect，再配置这一节。下面的客户端标识和回调地址只是格式示例，要换成接入客户端实际使用的值：

```json
"YggdrasilConnect": {
  "Enabled": true,
  "Issuer": "https://skin.example.com",
  "SharedClientId": "your-launcher-client-id",
  "SharedClientRedirectUris": ["https://launcher.example.com/callback"],
  "AllowImplicitFlow": false,
  "SigningPrivateKeyPem": "",
  "EncryptionPrivateKeyPem": "",
  "AccessTokenTtlSeconds": 3600,
  "RefreshTokenTtlSeconds": 604800,
  "AuthorizationCodeTtlSeconds": 600,
  "DeviceCodeTtlSeconds": 600
}
```

`Issuer` 是对外发布的身份服务地址，不要填传统 Yggdrasil API 地址。生产环境必须使用 HTTPS；只有 `Development` 环境允许 `http://127.0.0.1:5294` 这样的回环 IP 地址作为 HTTP issuer，`http://localhost:5294` 不满足当前 issuer 检查。

回调 URI 要与客户端实际请求的一致，支持 HTTPS 或本机回环 HTTP，不允许 `#fragment`。服务支持授权码、刷新令牌和设备码流程，授权码使用 PKCE；没有明确需求就保持 `AllowImplicitFlow: false`。签名和加密私钥留空会自动生成并持久化。

首次初始化后通过管理端保存配置，并重启应用；OpenID 配置文档位于 `https://skin.example.com/.well-known/openid-configuration`。

## 截图

完全不会前端，拿 AI 糊的，不过还是可以的。下面先保留仓库里已有的截图，页面以实际运行版本为准。

<details>
<summary>点击查看</summary>

主页

![](assets/mainpage.png)

登录

![](assets/login.png)

仪表盘

![](assets/dashboard.png)

材质库

![](assets/library.png)

预览

![](assets/preview.png)

</details>

## 其他

还有不少地方需要慢慢打磨，遇到问题可以带上复现步骤和脱敏后的日志提 issue。密码、令牌、邮箱验证码和私钥就不用一起发了。
