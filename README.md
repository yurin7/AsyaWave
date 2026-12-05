<p align="center"><img src="docs/images/app-icon.png" width="88" alt="AsyaWave 图标"></p>
<h1 align="center">AsyaWave // 4625 kHz</h1>
<p align="center">
  基于 <strong>C# (.NET 9) + Avalonia UI 11 + SkiaSharp + SQLite + Mihomo v1.19.34</strong> 打造的 Windows 原生无 YAML 代理客户端。<br>
  <sub>灵感取自 <em>Z.A.T.O. // I Love the World and Everything In It</em> ——「冰冷的数字世界里，依然爱着世界的感性」。</sub>
</p>
<p align="center">
  <strong><a href="https://github.com/yurin7/AsyaWave/releases/latest">下载正式版安装包</a></strong>
  · <a href="https://github.com/yurin7/AsyaWave/releases/tag/preview">下载 Preview 预览版</a>
  · <a href="#操作演示">操作演示</a>
  · <a href="#构建与打包">构建与打包</a>
</p>

---

## 操作演示

<table>
  <tr>
    <td align="center" width="50%">
      <strong>01 概览 · 3D 线框地球与模式切换</strong><br><br>
      <a href="docs/demos/globe-overview.gif"><img src="docs/demos/globe-overview.gif" alt="3D 极地线框地球拖拽旋转与 RULE/GLOBAL/DIRECT 模式切换演示"></a><br>
      <sub>拖拽旋转 3D 线框地球观察节点大圆电波链路，一键切换 <code>RULE</code> / <code>GLOBAL</code> / <code>DIRECT</code> 与全局出口。</sub>
    </td>
    <td align="center" width="50%">
      <strong>02 代理 · 双栏工作台与 UE 蓝图链式代理</strong><br><br>
      <a href="docs/demos/proxy-relay-drag.gif"><img src="docs/demos/proxy-relay-drag.gif" alt="从节点池拖拽节点插入 UE 蓝图链式代理组与点击切换出口演示"></a><br>
      <sub>点按切换策略组出口，从左侧节点池长按拖入 <code>relay</code> 蓝图节点链精确插阶，贝塞尔连线实时跟随重排。</sub>
    </td>
  </tr>
  <tr>
    <td align="center" colspan="2">
      <strong>03 规则 · 路由探测与四区拖拽改挂目标</strong><br><br>
      <a href="docs/demos/rules-workbench.gif"><img src="docs/demos/rules-workbench.gif" width="760" alt="域名路由路径探测与拖拽规则到左侧分流目标栏改挂演示"></a><br>
      <sub>输入域名一键探测真实命中规则与链式出口，直接将规则拖放至左侧目标栏即可改挂分流策略。</sub>
    </td>
  </tr>
</table>

---

## 核心特点

- **彻底告别手写 YAML**：节点、订阅、策略组、规则、在线规则集全部原子化持久化至 SQLite，单向自动编译标准 `runtime.yaml` 并热重载至 Mihomo 内核。
- **01 概览（3D 极地线框地球）**：可拖拽旋转的 SkiaSharp GPU 3D 线框地球，从节点坐标绘制大圆电波弧线，支持 `RULE` / `GLOBAL`（含全局出口选择）/ `DIRECT` 模式切换与系统代理、TUN 状态一键开关。
- **02 代理（双栏直觉式工作台 + UE 蓝图链式策略组）**：
  - 左侧**节点池**常驻可搜索，支持万能入口粘贴 `vless/vmess/hy2/trojan/ss/tuic/wg/Base64/YAML`、订阅链接及手动填写；
  - 右侧**策略组看板**支持拖拽加入、跨组移动、拖回左侧节点池移出、点按即切出口、嵌套组环路拦截、撤销/重做（`Ctrl+Z` / `Ctrl+Y`），每张组卡及底部 `DIRECT` / `REJECT` 系统策略卡均内嵌可折叠的**本组规则**（支持跨卡拖拽改挂目标）；
  - **`relay` 链式代理策略组**内置 SkiaSharp GPU 绘制的 **UE 蓝图节点链**（`01 ──▶ 02 ──▶ 03 ──▶ + 加一阶`），支持从节点池拖入精确插阶、链内拖拽实时让位换序与贝塞尔连线动态跟随，编译时自动展开为 Mihomo 1.19 兼容的 `dialer-proxy` 链路且不污染独立节点。
- **03 规则（四区优先级 + 拖放改挂目标 + 在线规则集 & GEO 预置）**：
  - 按 Mihomo 真实匹配顺序划分为 **01 本地精确规则 → 02 在线规则集（MetaCubeX `.mrs` / Loyalsoldier / ACL4SSR / 自定义 URL，支持自动更新与本地缓存）→ 03 GEO 离线数据 → 04 兜底规则（`MATCH` 锁定末尾）**；
  - 支持直接拖到左侧目标栏改挂策略组、区内拖拽排序、以及域名路由路径探测。
- **04 连接 & 05 系统**：实时连接与进程流量详情透视、内置 Mihomo `v1.19.34`、Windows 系统代理、TUN 协议栈（`MIXED` / `SYSTEM` / `GVISOR` + 独立 Windows 后台服务免重复 UAC）、订阅源指纹增量同步、实时内核日志与只读 `runtime.yaml` 透视。

---

## 安装与使用

1. 前往 [Releases](https://github.com/yurin7/AsyaWave/releases/latest) 下载：
   - **正式安装包（推荐）**：`AsyaWave-Setup-<version>-win-x64.exe`（基于 Inno Setup，支持单用户免提权或全局安装，内含完整 .NET 9 运行时、Mihomo 内核与 TUN 后台服务组件，卸载时自动清理服务）。
   - **绿色免安装版**：`AsyaWave-<version>-win-x64.zip`，解压后直接运行 `AsyaWave.exe`。
2. 首次启动可在 `02 代理` 中导入订阅或粘贴分享链接；所有配置与 SQLite 数据库独立保存在 `%LocalAppData%\AsyaWave\`，升级或重装软件不会丢失配置。
3. 如需使用 **TUN 虚拟网卡全局接管**，可在 `05 系统` 中点击「授权服务」完成一次服务注册，之后开关 TUN 无需再次弹出 UAC。

---

## 自动打包与版本规范

仓库通过 GitHub Actions（[`.github/workflows/release.yml`](.github/workflows/release.yml)）实现全自动版本递增与双分支构建发布：

- **推送到 `release` 分支（正式分发版）**：自动构建当前稳定版本的正式安装包与便携压缩包，并发布为 GitHub 正式 Release（`Latest`）。版本号优先采用 [`Directory.Build.props`](Directory.Build.props) 中定义的 `VersionPrefix`；若对应 `v*` 标签已发布过，则自动递增修订号（如 `v1.1.5`），同时继续兼容手动推送 `v*` 标签触发正式发布。
- **推送到 `main` 分支（测试预览版）**：自动根据提交计数递增预览版本号（`<VersionPrefix>-preview.<commit_count>`，PE `FileVersion` 同步递增为 `<Major>.<Minor>.<commit_count>.0`），运行全部单元测试，打包 Win-x64 自包含安装包与便携压缩包，并滚动更新至 [`preview`](https://github.com/yurin7/AsyaWave/releases/tag/preview) 预发布版本。
- **Pull Request**：由 [`.github/workflows/ci.yml`](.github/workflows/ci.yml) 自动执行完整编译与测试验证。

---

## 构建与打包

本地开发与验证（需要 .NET 9 SDK；构建安装包另需 Inno Setup 6）：

```powershell
# 运行单元测试
dotnet test

# 仅编译 Release
dotnet build -c Release

# 一键测试 + 发布自包含产物 + 编译正式安装包与便携 ZIP（输出至 release\）
.\scripts\build-release.ps1
```

如本地尚未放置 `src\AsyaWave.Desktop\core\mihomo.exe`，可附加 `-DownloadCore` 参数自动拉取 [`mihomo.version`](mihomo.version) 指定的官方内核。
