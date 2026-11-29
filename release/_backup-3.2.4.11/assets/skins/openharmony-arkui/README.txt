OpenHarmony · ArkUI 清悦 1.0.0

这是为 deepsleep 制作的原创非官方亮色叠加皮肤。
视觉采用浅灰画布、白色圆角卡片、蓝色胶囊按钮和轻量进入动效。
版本参考：OpenHarmony 6.1 Release；不表示官方授权、官方皮肤或完整复刻。
参考资料：
https://github.com/openharmony/docs/blob/master/zh-cn/release-notes/OpenHarmony-v6.1-release.md
所提供发布说明中的 ArkUI 更新主要涉及列表动效、文字显示、组件生命周期及 Navigation 分割线，并非完整视觉设计规范。

安装后在“设置 → 扩展”里选择本皮肤并点击“使用”。建议搭配亮色模式。
关闭叠加皮肤即可恢复模式自带外观，不修改程序原始界面文件。
字体优先使用已安装的 HarmonyOS Sans，否则回退到微软雅黑等系统字体；不包含字体文件。

可读性：正文、次要文字、选中项、主要按钮、占位文字、停止、继续及禁用按钮的指定前景/背景色对已按 WCAG 对比度公式检查，均不低于 4.5:1。这不是对整个软件全部动态内容的无障碍认证。
使用 body.skin-on 限定覆盖范围，支持 prefers-reduced-motion，保持工具过程内容由外层统一滚动。

验证情况：theme.json 已成功解析；CSS 花括号配对检查通过；本机 Edge 无头模式已生成离线预览截图。
离线预览使用本机原始 HTML/CSS 和模拟聊天内容，不连接后端，不包含私人聊天记录或密钥。
未完成实际应用全部设置页与动态状态的人工交互验证。
图片生成接口返回异常，因此本包未包含生成壁纸，使用 CSS 底色与卡片呈现外观。

外部预览：D:\work\openharmony-arkui-preview.html
预览截图：D:\work\openharmony-arkui-preview.png
