# 界面素材

## 项目标志

`nscl-logo.svg` 是 README 使用的 NSCL 标志，沿用启动器的四角星与深绿配色。

`nscl-icon.png` 与多尺寸 `nscl.ico` 使用相同图形，作为品牌素材保留。WinUI 使用 `ui/NorthStar.WinUI/Assets/AppIcon.ico`，由 C# 工程设置应用图标；C# CLI 和中继不嵌入桌面窗口图标资源。

WinUI 的界面插画与标志位于 `ui/NorthStar.WinUI/Assets/`。

## 默认角色纹理

`steve.png` 来自 Minecraft Java Edition 1.20.1 客户端资源中的
`assets/minecraft/textures/entity/player/wide/steve.png`，作为默认角色纹理保留。
WinUI 使用 `ui/NorthStar.WinUI/Assets/Steve.png`，通过 C# 解码、规范化纹理并渲染可旋转的 3D 角色。
