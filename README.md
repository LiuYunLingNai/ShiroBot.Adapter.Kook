# ShiroBot.Adapter.Kook

ShiroBot 的 KOOK 原生适配器，包 ID 和平台 ID 均为 `kook`。源码位于 `plugins/ShiroBot.Adapter.Kook`。

实现依据为 [ShiroBot 适配器开发文档](https://docs.shiroka.org/adapter/)及 [KOOK 官方 API 文档](https://developer.kookapp.cn/doc/intro)。

## 功能

| 能力 | 支持情况 |
| --- | --- |
| WebSocket 连接 | HELLO 校验、25～35 秒心跳、PONG 超时检测、指数退避重连 |
| 会话恢复 | 使用 session_id 和已处理 sn 恢复，服务端要求重连时清空旧会话 |
| 入站事件 | 频道消息、私聊消息、消息编辑和删除；其他系统事件保留为 PlatformEvent |
| 消息段 | 文本、KMarkdown、用户和全体提及、引用、图片、视频、文件、音频附件、原生卡片 |
| 消息发送 | 频道和私聊发送、删除、编辑、消息详情和最多 50 条历史查询 |
| 资源上传 | HTTP(S)、本地绝对路径、file URI、base64 URI、data URI |
| 查询服务 | 机器人身份、用户、频道、成员及私聊联系人 |
| 频道管理 | 修改频道名 |
| 可选扩展 | IFileService，以及当前 KOOK 实例的 IKookApi |

混合消息按原顺序转换为一条 KOOK 卡片。纯文本会转义 KMarkdown 特殊字符，MarkdownSegment 使用 KOOK 的 KMarkdown 语法。
原生卡片通过 `RawSegment("kook", "card", json)` 发送，json 为 KOOK 卡片数组。
上传先取得当前机器人拥有的资源 URL，插件上传接口返回的 FileId 可以再作为资源 URI 发送。

SDK 的交互按钮、置顶、输入状态、踢人和禁言等未列出的服务方法会返回明确的不支持异常。
音频能力用于音频文件消息，语音频道通话、音乐播放和 Webhook 接入尚未实现。
长消息不自动拆分，正文或卡片 JSON 超过 8000 字符时会报错。原生卡片支持 1～5 张，混合消息最多 50 个模块。

## 环境

- ShiroBot / SDK 1.0.6。
- 构建使用 .NET 11 SDK。
- 一个 KOOK Bot Token，机器人在 KOOK 开发者后台设置为 WebSocket 模式。

## 本地构建

```powershell
cd plugins/ShiroBot.Adapter.Kook
dotnet build -c Release
dotnet run --project tests/KookChecks -c Release
```

主程序集为 `bin/Release/net11.0/ShiroBot.Adapter.Kook.dll`。
预先构建的安装包放在 `artifacts/ShiroBot.Adapter.Kook-1.0.0.zip`。

## 安装与配置

在 ShiroBot Dashboard 的「适配器」页面安装 DLL 或 ZIP，然后添加一个 KOOK 实例，在实例配置中填写 Bot Token 并启用。
宿主按适配器包管理实例，安装包不会自动创建已启用的账号。

命令行安装示例，在 ShiroBot 宿主目录运行。

```powershell
./ShiroBot adapter install ./ShiroBot.Adapter.Kook.dll
./ShiroBot adapter create kook kook-main --name "KOOK"
./ShiroBot adapter config kook-main
```

编辑对应实例配置后，通过 Dashboard 启动，或者在宿主停止时使用离线 CLI 启用。

```powershell
./ShiroBot adapter enable kook-main
```

配置示例见 `config.example.toml`。Token 通过宿主配置保存，适配器不会把它写入日志。
修改运行实例的 Token 等连接设置后，停止并重新启动该实例。
默认忽略机器人消息，自身消息始终过滤。

## 平台模型

频道消息的 Channel.Id 是 KOOK 文字频道 ID，Channel.GuildId 是服务器 ID。
私聊的 Channel.Id 是对方用户 ID，适配器在查询私聊历史时自行解析 chat_code。
ID 全程使用字符串，避免大整数精度损失。
BotEvent.Raw 保存独立的 JsonElement，未知系统事件使用其原始 extra.type 作为 PlatformEvent.Kind。
事件 sn 在订阅者接收完成后更新，乱序事件暂存，重复 sn 丢弃。

## 验证范围

离线测试使用模拟 HTTP 和 WebSocket，覆盖 Bot 鉴权、限速、取消、消息映射、媒体上传、心跳、恢复参数、排序去重及启停清理。
这些测试不会连接 KOOK，也不需要 Token。
当前没有使用真实 KOOK Bot Token 做消息收发联调。
