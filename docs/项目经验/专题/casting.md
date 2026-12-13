# 投屏与直播回看

## 接收手机媒体

在「投屏」页开启接收。手机与电脑连到同一路由器后，在视频应用的播放器中选择「流光影院 · 电脑名」，或用 iPhone、iPad 和安卓手机的相机扫码。扫码页可发送不超过 2 GB 的音视频文件、HTTP(S) 音视频或直播直链，以及磁力链接。磁力播放会再请求一次连接节点的确认。

电脑收到请求后，页面会显示确认条，并播放系统提示音。窗口在后台时任务栏会闪烁，在托盘时可通过通知打开窗口。接收后可全屏、调音量和保存可下载的媒体。音乐进入同一个音乐播放器，点播视频和投屏视频共用进度条，可用键盘或鼠标定位。下载保存在选择的目录，并添加到「媒体库 → 下载」。HLS 点播会同时保存离线播放列表和分段；仍在更新的直播无法保存为完整文件。

## 手机搜不到电脑

- 在应用内使用播放器的 TV 图标。iPhone 上需允许该视频应用访问「本地网络」。[Apple 本地网络权限说明](https://support.apple.com/zh-cn/102229)
- 电脑和手机要在互通的局域网。访客网络和无线设备隔离可能阻断组播。电脑使用网线时可在扫码窗口选择与手机同一路由器的网络。
- 投屏页显示设备搜索应答数。手机刷新列表后，若数字一直为零，可检查 Windows 专用网络的防火墙权限及路由器的组播设置。若数字增加且手机仍不显示，则应检查应用的设备筛选、设备描述可达性及所选视频是否允许投屏。
- 爱奇艺和芒果 TV 公布了 DLNA / AirPlay 兼容条件。哔哩哔哩也区分通用电视设备与其电视端应用。专用电视端、版权限制和平台自有协议可能影响发现或播放。[爱奇艺](https://www.iqiyi.com/common/pushvideo.html) · [芒果 TV](https://app.mgtv.com/tpzs/zh-CHS/) · [哔哩哔哩](https://www.bilibili.com/blackboard/activity_toupinghelp.html)

## 从流光影院发送

视频和音乐播放器的「投屏」会打开 Windows 设备选择器。视频可选兼容的 DLNA 或 Miracast 设备，音乐还可选 Windows 识别的蓝牙音频设备。连接后，播放器显示设备名，并继续提供播放、暂停、进度和音量。切集会尝试在同一个设备继续播放。进度定位、音量及重新载入媒体取决于接收端能力。已经在本机打开的磁力媒体需先准备好文件；带登录 Cookie 或授权头的来源保留在本机播放。[Microsoft Windows 媒体投送](https://learn.microsoft.com/en-us/windows/apps/develop/media-playback/media-casting) · [Microsoft 蓝牙音频](https://learn.microsoft.com/en-us/windows-hardware/drivers/bluetooth/bluetooth-classic-audio)

AirDrop 是 Apple 的近距离文件传输协议，依赖蓝牙和 Apple 的点对点 Wi-Fi。AirPlay 负责视频投送和屏幕镜像。本版在 Windows 上提供 iPhone / iPad 的扫码接收通道。系统 AirDrop 列表、AirPlay 屏幕镜像，以及仅支持 Apple AirPlay 的接收设备仍未接入。[Apple AirDrop](https://support.apple.com/en-ie/guide/security-pdf/sec2261183f4/web) · [Apple AirPlay](https://support.apple.com/zh-cn/102661) · [OpenDrop 平台限制](https://github.com/seemoo-lab/opendrop#requirements)

## 直播节目单和回看

直播播放器用「线路」切换同频道的地址。点击时钟图标查看按播出时间排列的节目单。字幕菜单提供实时字幕与实时翻译，弹幕仅在手动匹配、加载本地弹幕或直播源提供弹幕时显示。

支持时移的直播会显示可拖动进度条。M3U 频道声明 `catchup-source` 时，支持 `default`、`append` 及 `shift` 的常用回看模板。可以拖动最近三小时的回看进度，或从节目单跳转至回看窗口内的节目。播放回看时，点「回到直播」返回实时画面。直播源没有回看地址或可定位时间窗时，节目单只展示播出信息。[IPTV Simple M3U 回看约定](https://github.com/kodi-pvr/pvr.iptvsimple/blob/Piers/README.md)

## 接收端实现

接收开启后，SSDP 在可用 IPv4 局域网接口通告设备。应答从收到搜索的接口发出，附该接口可访问的 HTTP 设备描述地址，并在网卡变更后更新。设备身份在相同数据目录保持稳定。SOAP 实现 AVTransport、RenderingControl、ConnectionManager，GENA 仅向当前订阅方的地址发送有限期的状态通知。未确认的媒体暂不交给解码器。离开投屏页或停止接收后会关闭监听并清理未保存的临时文件。[UPnP 设备架构](https://upnp.org/specs/arch/UPnP-arch-DeviceArchitecture-v2.0-20140901.pdf) · [MediaRenderer 服务规范](https://openconnectivity.org/developer/specifications/upnp-resources/upnp/mediaserver1-and-mediarenderer1/)
