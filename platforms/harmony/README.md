# HarmonyOS / 鸿蒙

ProtectCleaner 的清理核心（Windows 服务 SCM、注册表、内核驱动）是 Windows 专有机制，无法在 HarmonyOS 上运行。
HarmonyOS 端提供以下两种方式访问发布页与下载：

## 方式一：PWA（推荐，无需打包）
发布页已提供 Web App Manifest 与 Service Worker（`docs/manifest.webmanifest`、`docs/sw.js`）。
在 HarmonyOS 浏览器中打开 https://singcaigorlan.github.io/protect-cleaner/ ，选择
“添加到主屏幕 / 添加至桌面”即可作为独立应用启动（离线可显示缓存页面）。

## 方式二：DevEco Studio 套壳（使用 ArkTS Web 组件，自行打包 HAP）
1. 打开 DevEco Studio，新建 Empty Ability 工程（API 12+）；
2. 将 `entry/src/main/ets/pages/Index.ets` 替换为：

```ts
import web_webview from '@ohos.web.webview';

@Entry
@Component
struct Index {
  controller: web_webview.WebviewController = new web_webview.WebviewController();

  build() {
    Column() {
      Web({ src: 'https://singcaigorlan.github.io/protect-cleaner/', controller: this.controller })
        .width('100%')
        .height('100%')
        .domStorageAccess(true)
        .javaScriptAccess(true)
    }
    .backgroundColor('#161b23')
  }
}
```

3. 在 `module.json5` 的 `requestPermissions` 中添加 `ohos.permission.INTERNET`；
4. 使用 DevEco Studio 的 Build → Hap(s) 打包签名即可安装到 HarmonyOS 设备。
   （GitHub 托管 runner 没有 DevEco 工具链，因此 HAP 需本地构建，CI 不产出。）
