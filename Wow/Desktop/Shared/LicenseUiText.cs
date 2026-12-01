using Wow.Application.Licensing;
using Wow.Core.Localization;

namespace Wow.Desktop.Shared;

internal static class LicenseUiText
{
    public static string Describe(LicenseRuntimeState state)
    {
        return DescribeError(state.ErrorCode);
    }

    public static string DescribeError(string? errorCode)
    {
        return errorCode switch
        {
            null or "" => UiText.Get("需要激活。"),
            "INVALID_CDKEY_FORMAT" => UiText.Get("卡密格式不正确。"),
            "LICENSE_NOT_FOUND" => UiText.Get("卡密不存在。"),
            "LICENSE_NOT_ACTIVATED" => UiText.Get("卡密尚未激活。"),
            "LICENSE_NOT_ENABLED" => UiText.Get("卡密尚未启用。"),
            "LICENSE_DISABLED" => UiText.Get("卡密已被禁用。"),
            "LICENSE_REVOKED" => UiText.Get("卡密已永久废弃。"),
            "LICENSE_LOCKED" => UiText.Get("卡密已临时锁定。"),
            "LICENSE_EXPIRED" => UiText.Get("卡密已过期。"),
            "INSTANCE_MISMATCH" => UiText.Get("卡密已绑定其他客户端。"),
            "SESSION_NOT_FOUND" => UiText.Get("授权会话不存在。"),
            "SESSION_REVOKED" => UiText.Get("授权会话已被替换或撤销。"),
            "SESSION_EXPIRED" => UiText.Get("授权会话已过期。"),
            "ACTIVATION_GENERATION_MISMATCH" => UiText.Get("授权已被管理员重置。"),
            "LOCAL_LICENSE_ALREADY_CONFIGURED" => UiText.Get("当前客户端已经保存了另一张卡密。"),
            "LOCAL_CREDENTIAL_READ_FAILED" => UiText.Get("无法读取本地授权凭证。"),
            "LOCAL_CREDENTIAL_WRITE_FAILED" => UiText.Get("无法保存本地授权凭证。"),
            "LOCAL_CREDENTIAL_INVALID" => UiText.Get("本地授权凭证已损坏。"),
            "DEVICE_IDENTITY_UNAVAILABLE" => UiText.Get("无法读取当前电脑标识。"),
            "NETWORK_UNAVAILABLE" => UiText.Get("无法连接授权服务器。"),
            "REQUEST_TIMEOUT" => UiText.Get("连接授权服务器超时。"),
            "LICENSE_SERVER_UNAVAILABLE" => UiText.Get("授权服务器暂时不可用。"),
            "LICENSE_SERVER_NOT_CONFIGURED" => UiText.Get("尚未配置在线授权服务。"),
            "OFFLINE_GRACE_EXPIRED" => UiText.Get("联网验证超时，授权已暂停。"),
            "INVALID_SERVER_RESPONSE" => UiText.Get("授权服务器返回了无效响应。"),
            "HEARTBEAT_INTERNAL_ERROR" => UiText.Get("授权心跳发生内部错误。"),
            _ => UiText.Get("授权失败：") + errorCode
        };
    }

    public static string FormatStatus(LicenseRuntimeState state)
    {
        return state.Kind switch
        {
            LicenseRuntimeStateKind.Checking => UiText.Get("授权检查中"),
            LicenseRuntimeStateKind.Authorized => state.LicenseExpiresAt is null
                ? UiText.Get("授权：永久")
                : UiText.Get("授权至 ") + state.LicenseExpiresAt.Value.LocalDateTime.ToString("yyyy-MM-dd HH:mm"),
            LicenseRuntimeStateKind.OfflineGrace => UiText.Get("授权网络异常"),
            LicenseRuntimeStateKind.ActivationRequired => UiText.Get("授权：未激活"),
            LicenseRuntimeStateKind.Denied => UiText.Get("授权：已停止"),
            LicenseRuntimeStateKind.Unavailable => UiText.Get("授权：离线"),
            _ => UiText.Get("授权：未检查")
        };
    }
}
