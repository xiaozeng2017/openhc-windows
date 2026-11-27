package io.github.gcbond.openhc.tools.receiver

import io.github.gcbond.openhc.core.auth.InMemoryTrustStore
import io.github.gcbond.openhc.core.auth.LocalIdentity
import io.github.gcbond.openhc.core.auth.ServiceId
import io.github.gcbond.openhc.core.auth.TrustStore
import io.github.gcbond.openhc.core.auth.TrustStoreCodec
import io.github.gcbond.openhc.core.auth.TrustStoreSnapshot
import io.github.gcbond.openhc.core.auth.TrustedPeer
import io.github.gcbond.openhc.core.common.identity.IdentityAssets
import io.github.gcbond.openhc.core.hisight.AccessUnit
import io.github.gcbond.openhc.core.hisight.AccessUnitSink
import io.github.gcbond.openhc.core.hisight.HiSightInput
import io.github.gcbond.openhc.core.session.DisplaySettings
import io.github.gcbond.openhc.core.session.SessionEvent
import io.github.gcbond.openhc.core.session.SocketRunner
import io.github.gcbond.openhc.core.session.WifiNetwork
import io.github.gcbond.openhc.core.session.WirelessTimeouts
import io.github.gcbond.openhc.core.session.WirelessAction
import io.github.gcbond.openhc.core.session.WirelessEvent
import io.github.gcbond.openhc.core.session.WirelessReceiverConfig
import io.github.gcbond.openhc.core.session.WirelessReceiverSession
import io.github.gcbond.openhc.core.session.WirelessRunnerBridge
import io.github.gcbond.openhc.core.session.WirelessOutput
import java.io.BufferedReader
import java.io.File
import java.io.InputStreamReader
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.security.SecureRandom
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

/**
 * 无线接收端的 JVM 侧：协议与投屏全部交给 core:session，只有两件本机做不了的事
 * （蓝牙 RFCOMM 的监听与读写、开热点）通过回环 TCP 交给 C# 侧。
 *
 * 启动参数：identity.json、车机蓝牙地址、C# 桥端口、车机热点 IP、固定连接码。
 */
fun main(args: Array<String>) {
    val identityPath = args.getOrElse(0) { "D:/openhc-run/identity.json" }
    val bluetoothAddress = args.getOrElse(1) { "D8:B3:2F:45:42:14" }
    val bridgePort = args.getOrElse(2) { "7799" }.toInt()
    val localIp = args.getOrElse(3) { "192.168.137.1" }
    val pin = args.getOrElse(4) { "246813" }

    val assets = IdentityAssets.parse(File(identityPath).readText())
    val link = BridgeLink("127.0.0.1", bridgePort)
    val random = SecureRandom()

    var videoWidth = 0
    var videoHeight = 0
    val frameCount = AtomicLong()
    val videoBytes = AtomicLong()
    val lastFrameAt = AtomicLong(System.currentTimeMillis())
    val touchSeq = AtomicLong()
    val h264 = File("D:/toolchain/bt/stream.h264")
    if (h264.exists()) h264.delete()

    val sink = AccessUnitSink { unit: AccessUnit ->
        val frames = frameCount.incrementAndGet()
        videoBytes.addAndGet(unit.length.toLong())
        lastFrameAt.set(System.currentTimeMillis())
        if (frames == 1L) {
            val types = unit.nalTypes()
            link.send("log\tfirst video frame ${unit.length}B nal=${types.joinToString(",")}")
            link.send("video_start\t$videoWidth\t$videoHeight")
        }
        link.sendVideo(unit.data, unit.offset, unit.length)
    }

    val config = WirelessReceiverConfig(
        identity = assets,
        bluetoothAddress = bluetoothAddress,
        // 声明 GOP 与码率：不声明时手机按自己的默认 GOP 编，静止画面会长时间没有新帧，看起来像卡死。
        // 画幅回到横屏：手机自己会把竖屏镜像塞进横框（左右留黑边），坐标那条边由界面层按
        // 手机真实屏幕比例算出来，不再靠改画幅去凑。
        display = DisplaySettings(1280, 720, 30, 160, 1.0, gop = 30, bitrate = 4_000_000),
        trustStore = FileTrustStore(File("D:/openhc-run/trust.bin")),
        supportsUsb = false,
        pin = pin,
        touchInput = true,
        keyInput = true,
        random = random,
        // Windows 上开热点要走 WinRT 异步，起网实测要十几秒；默认的 10 秒会把它卡在"建网超时"。
        timeouts = WirelessTimeouts(
            networkStartMillis = 40_000,
            phoneJoinMillis = 40_000,
        ),
    )

    val session = WirelessReceiverSession(config, sink)
    val actions = AtomicInteger()

    val bridge = WirelessRunnerBridge(session) { output ->
        when (output) {
            is WirelessAction.ListenRfcomm ->
                link.send("rfcomm_listen\t${output.id}\t${output.uuid}\t${output.acceptId}\t${output.needChannelNumber}")
            is WirelessAction.ConnectRfcomm ->
                link.send("rfcomm_connect\t${output.id}\t${output.address}\t${output.uuid}")
            is WirelessAction.RfcommWrite -> {
                actions.incrementAndGet()
                link.send("rfcomm_write\t${output.id}\t${hex(output.bytes)}")
            }
            is WirelessAction.RfcommClose -> link.send("rfcomm_close\t${output.id}")
            is WirelessAction.StartWifiNetwork -> link.send("wifi_start\t${output.id}")
            is WirelessAction.StopWifiNetwork -> link.send("wifi_stop\t${output.id}")
            is WirelessEvent.PairingReady -> link.send("qr\t${output.qrCode}\t${output.pinCode}")
            is WirelessEvent.ConnectionInfoSent -> link.send("log\tconnection info sent port=${output.port} ch=${output.channel}")
            is WirelessEvent.DataChannelNegotiated -> link.send("log\tdata channel ok ${output.frequencyMhz}MHz")
            is WirelessEvent.WifiNetworkReady -> link.send("log\twifi ready ${output.frequencyMhz}MHz")
            is WirelessEvent.Ended -> link.send("ended\t${output.reason}")
            else -> link.send("log\t${output.toString()}")
        }
    }

    val runner = SocketRunner(bridge, { event: SessionEvent ->
        when (event) {
            is SessionEvent.VideoNegotiated -> {
                videoWidth = event.video.width
                videoHeight = event.video.height
                link.send("log\tvideo negotiated ${event.video}")
                // 反向触控的真正开关在 SETUP 的 Transport 里：remotePort=-1 就是手机没给回控，
                // 这时 mediaSetup 会把输入事件清空，触摸包会被静默丢弃，一条错误都不报。
                link.send(
                    "log\tVIDEO INPUT touch=${event.video.touchInput} key=${event.video.keyInput} " +
                        "remotePort=${event.video.remoteControlPort} events=${event.video.inputEvents} " +
                        "src=${event.video.sourceDeviceType}"
                )
            }
            is SessionEvent.VideoStarted -> link.send("log\tvideo started ${event.video}")
            is SessionEvent.ProjectionRequested -> link.send("log\tprojection requested port=${event.port}")
            is SessionEvent.Ended -> link.send("log\tsession ended ${event.reason}")
            else -> link.send("log\t${event.toString()}")
        }
        println("SESSION ${event.toString()}")
        System.out.flush()
    }, SocketRunner.Options(log = { line ->
        // 执行器默认把诊断日志丢进空实现：协议线程一旦意外结束，外面只会看到"画面不动了"。
        System.err.println("RUNNER $line")
        System.err.flush()
        link.send("log\tRUNNER $line")
    }))

    bridge.attach(runner)
    runner.start()

    // 观察用：每 2 秒报一次视频到达速率。以前"画面卡"只能靠人数日志时间戳，
    // 而"整整 65 秒后彻底静默"这种事连一行异常都不留，所以让它自己喊出来。
    val meter = Thread {
        var lastFrames = 0L
        var lastBytes = 0L
        var lastAt = System.currentTimeMillis()
        var lastStallAt = 0L
        while (true) {
            Thread.sleep(2000L)
            val now = System.currentTimeMillis()
            val frames = frameCount.get()
            val bytes = videoBytes.get()
            val dt = (now - lastAt) / 1000.0
            if (frames > lastFrames && dt > 0) {
                val fps = (frames - lastFrames) / dt
                val kbs = (bytes - lastBytes) / dt / 1024.0
                val idle = (now - lastFrameAt.get()) / 1000.0
                link.send(
                    "log\tRATE ${"%.1f".format(fps)}fps ${"%.0f".format(kbs)}KB/s " +
                        "frames=${frames} dropped=${link.videoDropped} " +
                        "avg=${if (frames > 0) bytes / frames else 0}B idle=${"%.0f".format(idle)}s"
                )
            } else if (now - lastFrameAt.get() > 3000 && now - lastStallAt > 10_000) {
                lastStallAt = now
                val idle = (now - lastFrameAt.get()) / 1000.0
                link.send("log\tRATE STALL 已经 ${"%.0f".format(idle)} 秒没有新帧（frames=${frames}）")
            }
            lastFrames = frames
            lastBytes = bytes
            lastAt = now
        }
    }
    meter.isDaemon = true
    meter.name = "rate-meter"
    meter.start()

    val picker = Thread {
        link.readLines { rawLine ->
            val line = rawLine.trimStart('\uFEFF')
            val parts = line.split('\t')
            when (parts[0]) {
                "rfc_listening" -> {
                    val id = parts[1].toIntOrNull() ?: return@readLines
                    val channel = parts[2].toIntOrNull() ?: 0
                    runner.submit { now -> bridge.onListening(id, channel, now) }
                }
                "rfc_accepted" -> {
                    val id = parts[1].toIntOrNull() ?: return@readLines
                    val address = parts.getOrElse(2) { "" }
                    runner.submit { now -> bridge.onAccepted(id, address, now) }
                }
                "rfc_data" -> {
                    val id = parts[1].toIntOrNull() ?: return@readLines
                    val bytes = unhex(parts.getOrElse(2) { "" }) ?: return@readLines
                    // 原始帧留痕：手机握手之后到底还发了什么，是我们判断断点的唯一依据。
                    link.send("log\tRX " + bytes.size + "B " + hex(bytes.copyOf(minOf(96, bytes.size))))
                    // 认证报文是外层 JSON：原样打出来，才能看清手机到底报了什么（是否有连接码、认的哪台车机）。
                    val asText = try { String(bytes, Charsets.UTF_8) } catch (_: Exception) { "" }
                    if (asText.startsWith("{") && asText.length <= 4000) {
                        link.send("log\tRXJSON " + asText)
                        // 握手报文里除了 has_pin，还带着手机屏幕尺寸和桌面能力：以前全丢了，这里至少先读出来。
                        fun grab(pattern: String): String? = Regex(pattern).find(asText)?.groupValues?.get(1)
                        val phoneW = grab("deviceWidth[^0-9]{0,8}([0-9]+)")
                        val phoneH = grab("deviceHeight[^0-9]{0,8}([0-9]+)")
                        if (phoneW != null && phoneH != null) {
                            val desktops = grab("supportDesktops[^\\[]*\\[([^\\]]*)\\]")?.replace("\"", "")?.replace(" ", "")
                            val multi = grab("supportMultiProjection[^a-z]{0,6}(true|false)")
                            val launcher = grab("_launcher[^a-z]{0,6}(true|false)")
                            link.send("log\tPHONE ${phoneW}x$phoneH desktops=[$desktops] multi=$multi launcher=$launcher")
                        }
                    }
                    runner.submit { now -> bridge.onData(id, bytes, 0, bytes.size, now) }
                }
                "rfc_closed" -> {
                    val id = parts[1].toIntOrNull() ?: return@readLines
                    runner.submit { now -> bridge.onClosed(id, now) }
                }
                "rfc_error" -> {
                    val id = parts[1].toIntOrNull() ?: return@readLines
                    val message = parts.getOrElse(2) { "error" }
                    runner.submit { now -> bridge.onIoError(id, message, now) }
                }
                "wifi_ready" -> {
                    val id = parts[1].toIntOrNull() ?: return@readLines
                    val network = WifiNetwork(
                        localIp = parts.getOrElse(2) { localIp },
                        ssid = parts.getOrElse(3) { "" },
                        bssid = parts.getOrElse(4) { "" },
                        passphrase = parts.getOrElse(5) { "" },
                        frequencyMhz = parts.getOrElse(6) { "2437" }.toIntOrNull() ?: 2437,
                    )
                    runner.submit { now -> bridge.onWifiNetworkReady(id, network, now) }
                }
                "touch" -> {
                    val action = parts.getOrElse(1) { "MOVE" }
                    val x = parts.getOrElse(2) { "0" }.toIntOrNull() ?: 0
                    val y = parts.getOrElse(3) { "0" }.toIntOrNull() ?: 0
                    if (videoWidth <= 0 || videoHeight <= 0) return@readLines
                    val mapped = when (action) {
                        "DOWN" -> HiSightInput.Touch.Action.DOWN
                        "UP" -> HiSightInput.Touch.Action.UP
                        else -> HiSightInput.Touch.Action.MOVE
                    }
                    val input = HiSightInput.Touch(
                        mapped,
                        listOf(HiSightInput.Point(0, x.coerceIn(0, videoWidth - 1), y.coerceIn(0, videoHeight - 1))),
                        videoWidth,
                        videoHeight,
                    )
                    runner.submit { _ ->
                        // 触摸是"外来事件"，不能让它把协议线程带走：
                        // 一次非法序列（例如没按下就直接 MOVE）不该让画面跟着停住。
                        try {
                            val sent = bridge.sendInput(input)
                            val n = touchSeq.incrementAndGet()
                            if (n == 1L || n % 20L == 0L) {
                                val p = input.points.firstOrNull()
                                val at = if (p == null) "(-,-)" else "(${p.x},${p.y})"
                                link.send("log\ttouch#$n $action $at -> ${sent.size} 条输出")
                            }
                            sent
                        } catch (e: Exception) {
                            link.send("log\ttouch 丢弃（$action ${x},${y}）：${e.javaClass.simpleName}: ${e.message}")
                            emptyList()
                        }
                    }
                }
                "stop" -> runner.stop()
                else -> println("BRIDGE $line")
            }
        }
    }
    picker.isDaemon = true
    picker.name = "bridge-picker"
    picker.start()

    link.send("log\treceiver ready model=${assets.host.fullModel} bt=$bluetoothAddress")
    println("RECEIVER READY")
    System.out.flush()

    // 协议线程一死，session.isEnded 不会变真，原来这里会永远睡下去：
    // 进程还在、日志不再增长、手机侧看就是画面停在某一帧、触摸也没反应。这里要能自己发现。
    while (!session.isEnded) {
        if (runner.awaitTermination(0)) {
            val why = runner.failure?.let { "${it.javaClass.simpleName}: ${it.message}" } ?: "协议线程已退出但会话未正常结束"
            link.send("log\tRECEIVER LOST $why")
            System.err.println("RECEIVER LOST $why")
            System.err.flush()
            break
        }
        Thread.sleep(500)
    }
    Thread.sleep(1500)
    println("RECEIVER ENDED frames=${frameCount.get()}")
    System.out.flush()
}

/** 落盘的信任存储：配对成功后记在盘上，重启后仍认这台手机。 */
private class FileTrustStore(private val file: File) : TrustStore {
    private val inner: InMemoryTrustStore

    init {
        val snapshot = if (file.exists()) {
            try {
                TrustStoreCodec.decode(file.readBytes())
            } catch (e: Exception) {
                TrustStoreSnapshot.EMPTY
            }
        } else {
            TrustStoreSnapshot.EMPTY
        }
        inner = InMemoryTrustStore(snapshot)
    }

    override fun findLocalIdentity(serviceId: ServiceId, authId: ByteArray): LocalIdentity? =
        inner.findLocalIdentity(serviceId, authId)

    override fun findPeer(serviceId: ServiceId, authId: ByteArray): TrustedPeer? =
        inner.findPeer(serviceId, authId)

    override fun commitPairing(identity: LocalIdentity, peer: TrustedPeer) {
        inner.commitPairing(identity, peer)
        file.absoluteFile.parentFile?.mkdirs()
        file.writeBytes(TrustStoreCodec.encode(inner.snapshot()))
    }
}

/** 回环 TCP 上的行协议：`tag\targs…`，字节一律十六进制。 */
private class BridgeLink(host: String, port: Int) {
    private val socket = Socket()
    private val out: OutputStream
    private val queue = LinkedBlockingQueue<String>(4096)
    private val videoQueue = LinkedBlockingQueue<ByteArray>(4)

    init {
        socket.connect(InetSocketAddress(host, port), 5000)
        socket.tcpNoDelay = true
        out = socket.getOutputStream()
        val writer = Thread {
            while (true) {
                val frame = videoQueue.poll()
                if (frame != null) {
                    writeLine("video\t" + hex(frame))
                    continue
                }
                val line = queue.poll(2, TimeUnit.MILLISECONDS)
                if (line != null) writeLine(line)
            }
        }
        writer.isDaemon = true
        writer.name = "bridge-writer"
        writer.start()
    }

    private fun writeLine(line: String) {
        try {
            synchronized(out) {
                out.write((line + "\n").toByteArray(Charsets.UTF_8))
                out.flush()
            }
        } catch (e: Exception) {
            // JVM 侧的出口断了就静默退出，会话自己会因为 I/O 失败收尾。
        }
    }

    fun send(line: String) {
        if (!queue.offer(line)) {
            queue.poll()
            queue.offer(line)
        }
    }

    fun sendVideo(data: ByteArray, offset: Int, length: Int) {
        // 队列只有 4 帧，满了丢最老的一帧。以前这里一声不吭，日志里看起来就像"手机只发了 8 帧"。
        if (videoQueue.size >= 4) {
            videoDropped++
            videoQueue.poll()
        }
        videoQueue.offer(data.copyOfRange(offset, offset + length))
    }

    /** 因为出口跟不上而被丢掉的帧数，只用于诊断。 */
    var videoDropped = 0L
        private set

    fun readLines(onLine: (String) -> Unit) {
        val reader = BufferedReader(InputStreamReader(socket.getInputStream(), Charsets.UTF_8))
        while (true) {
            val line = try { reader.readLine() } catch (e: Exception) { null } ?: return
            if (line.isNotEmpty()) onLine(line)
        }
    }
}

private fun hex(bytes: ByteArray): String {
    val sb = StringBuilder(bytes.size * 2)
    for (b in bytes) {
        val v = b.toInt() and 0xFF
        sb.append(HEX[v ushr 4]).append(HEX[v and 0x0F])
    }
    return sb.toString()
}

private fun unhex(text: String): ByteArray? {
    if (text.length % 2 != 0) return null
    val out = ByteArray(text.length / 2)
    for (i in out.indices) {
        val hi = digit(text[i * 2]) ?: return null
        val lo = digit(text[i * 2 + 1]) ?: return null
        out[i] = ((hi shl 4) or lo).toByte()
    }
    return out
}

private fun digit(c: Char): Int? = when (c) {
    in '0'..'9' -> c - '0'
    in 'a'..'f' -> c - 'a' + 10
    in 'A'..'F' -> c - 'A' + 10
    else -> null
}

private val HEX = "0123456789ABCDEF".toCharArray()
