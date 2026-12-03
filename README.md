# OpenHC Windows

**把 Windows 电脑当成一台 HiCar 车机。** 华为 / 荣耀手机无线投屏到电脑屏幕，鼠标可以反向点手机。

这是 [GGBondLab/OpenHC](https://github.com/GGBondLab/OpenHC) 的 Windows 端移植：协议部分仍然是 OpenHC 本体（JVM 里跑），Windows 只补它做不到的两件事——蓝牙 RFCOMM 收发和开热点。

> 状态：**v0.1 预览，能跑，但没打磨。** 只在华为畅享 90 Pro Max 和荣耀 Magic V6 上验证过。别拿它当产品。
>
> 觉得能用，给个 Star；不能用，开个 Issue 骂我。

## 下载安装

嫌上面那套编译流程麻烦的，直接下安装包：

**`OpenHC-Setup-1.0.exe`**（[Releases 页面](https://github.com/xiaozeng2017/openhc-windows/releases)）——双击，Welcome，选盘符，下一步，装完桌面就有快捷方式。

- 装的是 Windows 端：两个 exe、几个 Python 脚本、说明文档、蓝牙库
- 默认装在系统盘以外的第一个盘（比如 `D:\OpenHC Windows`），你可以改成任意目录
- 卸载：开始菜单 → OpenHC Windows → 卸载，或者控制面板 → 程序和功能
- **它只装 Windows 端**。OpenHC 本体（JVM 那份）还得自己编，见下面「怎么跑起来」第 1 步
- JDK 17、ffmpeg、Python 依赖也还得自己备，装在包里就是几百 MB 了，暂时没干

## 更新记录

**1.0（2026-12-03）**

- 界面重做：深色卡片式布局，顶部状态灯（等待手机 / 已连接）、右下角实时帧率、页脚署名
- 稳定性：加了看门狗——ffmpeg 崩了自己重启；java 或 LinkBridge 没了才整套重来，会话活着时绝不去碰后端
- 性能：日志状态栏改成只读文件尾巴 64 KB。以前每 1.2 秒整份读一遍，日志涨到上百 MB 就是卡顿来源之一
- 文件属性补了公司信息（豆包有限公司）、产品名与版本号，资源管理器里能看到
- 版本号统一为 1.0

**0.1**：第一版，能投屏、能反向触控

## 上游与署名

- 协议实现、HiCar 车机端本体：[GGBondLab/OpenHC](https://github.com/GGBondLab/OpenHC)，GPL-3.0，**版权归上游作者所有**
- 本仓库只做 Windows 端：界面、蓝牙 RFCOMM 桥、热点、BLE 广播，以及对 receiver 的少量适配改动
- 维护者：[@xiaozeng2017](https://github.com/xiaozeng2017)
- 这不是官方项目，上游作者没有参与 Windows 端的开发，也不为它背书

## 关于 AI 参与

这个仓库的 Windows 端代码和文档，**大部分是在 AI（豆包）协助下生成和修改的**：人负责提需求、接线、抓日志、判断现象，AI 负责写代码和改文案。协议层的实现来自上游，是人写的。

写清楚这点不是免责声明，是想让你知道该拿什么标准看它——它能跑，但没经过系统测试，尤其别拿它接车上的东西。

谁改了什么，见 [CONTRIBUTORS.md](CONTRIBUTORS.md)。

## 现在能做什么

- 无线连接：电脑开热点 → 手机扫二维码 → 配对一次后免码回连
- 画面：声明 1280×720@30、GOP 30、4Mbps，实测 15~30 fps 之间抖
- 反向触控：鼠标左键按下即手机触点按下，拖动即滑动
- 界面：左边二维码、右边画面、下面滚动日志；F11 全屏，鼠标中键切到独立的可缩放投屏窗

## 现在还不能做什么

- **没有声音。** 音频能力没有声明，声音留在手机上
- **帧率有锯齿。** 30fps 跑几秒会掉到 15fps 再追回来，还没定位到根因
- **黑边坐标只算了一半。** 手机是竖屏、画面是横屏，代码按手机真实宽高比推算内容区，但这套推算没有在多种机型上验证
- 有线、USB、多指手势、成文输入都没做

## 组成

| 目录 | 作用 |
| --- | --- |
| `windows/HeadUnit.cs` | 界面进程。ffmpeg 解码、画面显示、鼠标转触摸、拉起后端 |
| `windows/LinkBridge.cs` | 蓝牙桥。RFCOMM 监听手机、开热点、在 JVM 和界面之间转发 |
| `python/` | BLE 广播（让手机能发现这台"车机"）、开热点（WinRT 异步 API 走 PowerShell 会崩，用 Python 绑） |
| `receiver-overlay/` | 我们对 OpenHC 的改动，覆盖到上游同名路径后再编译 |

数据流：

```
手机 ──蓝牙──> LinkBridge ──TCP 7799──> OpenHC receiver (JVM) ──TCP 7800──> HeadUnit ──ffmpeg──> 画面
       └─Wi-Fi 热点──────────────────────────┘                                   │
鼠标 ──> HeadUnit ──TCP 7801──> LinkBridge ──RFCOMM──> 手机 <───────────────────┘
```

## 需要什么

- Windows 10 / 11 x64
- .NET Framework 4（系统自带，只用它自带的 `csc.exe` 编译）
- 一个蓝牙适配器（能被 Windows 识别、能进"可被发现"模式）
- 一块能开热点的无线网卡
- JDK 17
- ffmpeg（要能读 `pipe:0` 的 H.264 裸流）
- Python 3.11+，装 `winrt-Windows.Devices.Bluetooth.Advertisement`、`winrt-Windows.Networking.Connectivity`、`winrt-Windows.Networking.NetworkOperators`、`qrcode`、`pillow`
- `InTheHand.Net.Personal.dll`（蓝牙库，编译 `LinkBridge.exe` 要用）

## 怎么跑起来

1. **编 OpenHC 本体**

   ```powershell
   git clone https://github.com/GGBondLab/OpenHC.git D:\openhc
   # 把 receiver-overlay 里的文件按同名路径覆盖过去
   cd D:\openhc
   .\gradlew.bat :tools:receiver:installDist
   ```

2. **放 Python 依赖**

   把上面那几个包装到 `pyPath` 指的目录（也可以用系统 Python，把 `pyPath` 留空）。

3. **写配置**

   复制 `config.example.json` 成 `config.json`，放在 `HeadUnit.exe` 同目录。每一项都要改成本机实际值，尤其是：

   - `btMac`：本机蓝牙适配器地址（`设置 → 蓝牙和其他设备` 里能看到）
   - `identity`：车机身份文件，复制 `identity.example.json` 改成自己的路径
   - `receiverBat`：第 1 步编出来的 `openhc-receiver.bat`
   - `javaHome` / `ffmpeg` / `python`：本机路径

4. **编 Windows 端**

   ```powershell
   .\windows\build.ps1 -InTheHand "D:\path\to\InTheHand.Net.Personal.dll"
   ```

5. **启动**

   ```powershell
   .\windows\bin\HeadUnit.exe
   ```

   界面出二维码后，手机用「HiCar → 扫码连接」扫它。第一次要输连接码（`config.json` 的 `pin`），之后免码。

## 配置项

| 键 | 说明 |
| --- | --- |
| `root` / `btDir` | 运行时目录，日志和二维码都落这里 |
| `btMac` | 本机蓝牙地址，会写进二维码，手机按它认车机 |
| `title` | 窗口标题 |
| `carName` | 车机名（写进二维码和身份文件，**必须是 ASCII**，中文会把后面的 pin 挤丢） |
| `pin` | 首次配对连接码，6 位数字 |
| `ssid` / `pass` | 热点名和密码，手机连这个 |
| `carIp` | 热点上网关地址，一般 `192.168.137.1` |
| `python` / `pyPath` | Python 解释器、第三方包目录（写进 `PYTHONPATH`） |
| `javaHome` | JDK 17 根目录 |
| `receiverBat` | OpenHC receiver 的启动脚本 |
| `identity` | 车机身份 JSON |
| `ffmpeg` | ffmpeg 可执行文件 |
| `qrFallback` | 备用二维码图，可留空 |

## 已知坑

- **车机名不能是中文。** 二维码是 URL 拼接，中文会让 `pin` 和 `mac` 参数解析失败，手机只会提示"连接失败"
- **5GHz 热点 + 5GHz 上网会互相干扰。** 一颗网卡同时做 STA 和 AP 时，两边同频段会撞，表现为画面硬停、帧数冻结。把上网的 Wi-Fi 锚到 2.4GHz（`netsh wlan set profileparameter name="你的5G配置" connectionmode=manual`）能明显好转
- **单实例互斥。** 界面进程名不是 `HeadUnit` 而是 exe 自己的名字，杀进程时按 exe 名找，否则会留下旧实例占着单实例锁，新实例一启动就退出
- **`RTP/AVP/TCP` 没有 RTCP。** 手机回的 `rtcp_port=-1`，唯一的拥塞信号就是 TCP 背压，所以我们这边一慢，手机就降档

## 协议

全部来自 OpenHC 上游的文档和实现，仓库里没有任何华为私有二进制。想了解握手、认证、投屏协商，看上游的 `core/*/README.md`。

## 免责

- 与华为、荣耀无任何关系；HiCar 是华为的商标，这里只用来描述"兼容它的协议"
- 只做个人研究和自用，不保证稳定性，不对任何设备损坏负责
- 请遵守所在地法律和设备的用户协议

## License

GPL-3.0，见 `LICENSE`。上游版权归 [GGBondLab/OpenHC](https://github.com/GGBondLab/OpenHC) 的作者所有，本仓库是它的衍生作品。
