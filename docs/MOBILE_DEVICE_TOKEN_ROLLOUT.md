# 设备令牌（X-Device-Token）说明

## 现状

`/mg/auth/config` **始终**要求携带与 `deviceId` 匹配的 `X-Device-Token`
（即该设备注册时拿到的 `accessToken`），不再有开关。

原因：请求里只有 `deviceId` 就不再能领到密钥；`deviceId` 是明文头，不可作为身份。

## 客户端约定

- 注册/配对成功后保存服务端返回的 `accessToken`，随每个请求发送：
  `X-Device-Id` + `X-Device-Token`。
- 花记 Android：`AppRequestSigner`（`device_token_map`，EncryptedSharedPreferences）。
- 花记鸿蒙：`AppSigner`（`device_token_map`）。

## 首次失败排查

| 现象 | 原因 |
|------|------|
| `AuthConfig REJECTED: missing/invalid device token` | 客户端未保存令牌，或令牌与设备记录不一致 → 重新走一次注册 |
| 401 且签名失败日志指纹稳定 | 用的是根密钥而非本设备派生密钥 → 检查是否拿到 `/mg/register-device` 返回的 `sharedSecret` |

## 相关

- 每设备派生密钥的设计与验证记录见 `kotlin/docs/CREDENTIAL_SECURITY_PLAN.md` 的 P2-1。
