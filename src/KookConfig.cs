using ShiroBot.SDK.Config;

namespace ShiroBot.Adapter.Kook;

[ConfigModel]
public sealed class KookConfig
{
    [ConfigField("开发者后台的 Bot Token，不要填写用户 Token。", Label = "Bot Token", Type = "password", Order = 0)]
    public string Token { get; set; } = "";

    [ConfigField("忽略其他机器人发来的消息，自身消息始终忽略。", Label = "忽略机器人消息", Order = 1)]
    public bool IgnoreBots { get; set; } = true;

    [ConfigField("每次 HTTP 请求的总超时秒数。", Label = "HTTP 超时", Min = 1, Max = 120, Order = 2)]
    public int RequestTimeoutSeconds { get; set; } = 30;

    [ConfigField("本地或远程媒体上传的大小上限，单位 MiB。", Label = "上传大小上限", Min = 1, Max = 100, Order = 3)]
    public int MaxUploadMegabytes { get; set; } = 20;
}
