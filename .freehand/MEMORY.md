# 项目备忘

## 推送到远程（重要）
本机 git 默认凭据助手是 `manager`（GCM），无已存 GitHub 凭据时会弹交互式认证导致 `git push` 挂起超时。
GitHub CLI（gh 2.83.2）已以 VincentRoole 身份认证（keyring，repo 权限）。推送用一次性 gh 凭据助手：

```bash
GIT_TERMINAL_PROMPT=0 git -c credential.helper= -c "credential.helper=!gh auth git-credential" push origin master
```

（约 3 秒完成；不要改全局 git 配置。）

## 其他环境事实
- 本机常驻 `freehand-web.exe`（如 PID 15656）锁住 `bin/Release` —— Release 配置构建会报 MSB3021/3027 文件占用错误；构建/测试用 `-c Debug`。
- 本机无 pwsh，Shell/测试有 2 个 pwsh 用例会跳过；符号链接权限测试跳 1 个。
- 测试输出是中文本地化（"已通过!"/"失败!"），轮询测试日志时按此匹配。
