package io.github.gcbond.openhc.core.hisight.control

import io.github.gcbond.openhc.core.common.MalformedMessageException
import io.github.gcbond.openhc.core.hisight.HiSightConfig
import java.math.BigDecimal

/** 手机选定的视频参数。 */
internal class VideoSelection(val width: Int, val height: Int, val fps: Int)

/** SETUP 完成后交给会话的结果。[remoteControlPort] 为 -1 表示手机没给回控端口。 */
internal class MediaSetup(
    val selection: VideoSelection,
    val videoPort: Int,
    val remoteControlPort: Int,
    val inputEvents: List<String>,
    val inputVendors: List<String>,
    val sourceDeviceType: Int?,
)

/**
 * 能力协商：按配置生成 GET_PARAMETER 应答，校验手机 SET_PARAMETER 的选择。
 *
 * 选择要么整体通过、要么什么都不改：失败的一次选择不会污染上一次的有效结果。
 */
internal class Capabilities(private val config: HiSightConfig) {
    /** 声明的通用输入事件；单指和多指共用三项触摸事件，多指没有单独的能力名。 */
    val advertisedEvents: List<String> =
        (if (config.touchInput) TOUCH_EVENTS else emptyList()) +
            (if (config.keyInput || config.mediaKeyInput) KEY_EVENTS else emptyList())

    /** 手机可以不选回的事件：只为媒体键声明的两个按键事件（见 [HiSightConfig.mediaKeyInput]）。 */
    private val optionalEvents: Set<String> =
        if (config.mediaKeyInput && !config.keyInput) KEY_EVENTS.toSet() else emptySet()

    /** 手机必须完整选回的事件。 */
    private val requiredEvents: Set<String> = advertisedEvents.toSet() - optionalEvents

    /** 成文输入单独放在 vendor 列表里，不混进 GENERIC。 */
    val advertisedVendors: List<String> = if (config.textInput) listOf(TEXT_VENDOR) else emptyList()

    var selection: VideoSelection? = null
        private set
    private var inputEvents: List<String> = emptyList()
    private var inputVendors: List<String> = emptyList()
    private var sourceDeviceType: Int? = null

    /** 按查询顺序拼应答；查询了但没实现的名字直接省略，不声称支持。 */
    fun responseBody(query: ByteArray): String {
        val supported = HashMap<String, String>()
        supported["his_version"] = "1.1"
        supported["his_video_formats"] = videoFormats()
        supported["his_feature"] = "input_feature_set=;"
        supported["his_device_type"] = "device_type ${config.deviceType};subtype 0;"
        if (advertisedEvents.isNotEmpty()) {
            var value = "input_category_list=GENERIC;generic_cap_list=${advertisedEvents.joinToString(", ")};"
            if (advertisedVendors.isNotEmpty()) value += "vendor_cap_list=${advertisedVendors.joinToString(", ")};"
            supported["his_uibc_capability"] = value
        }
        val out = StringBuilder()
        for (name in ParameterText.queryNames(query)) {
            val value = supported[name] ?: continue
            out.append(name).append(": ").append(value).append("\r\n")
        }
        return out.toString()
    }

    private fun videoFormats(): String {
        val items = ArrayList<String>()
        items += "codecs 1"
        items += "fps ${config.fps}"
        config.gop?.let { items += "gop $it" }
        config.bitrate?.let { items += "bitrate $it" }
        items += "dpi ${config.dpi}"
        items += "scr-w ${config.screenWidth}"
        items += "scr-h ${config.screenHeight}"
        items += "width ${config.videoWidth}"
        items += "height ${config.videoHeight}"
        return items.joinToString(";")
    }

    /** 校验一次能力选择（不含触发命令）。没有 `his_video_formats` 时只更新输入选择。 */
    fun select(fields: Map<String, String>) {
        // 未登记的 his_* 项（荣耀等机体会带）一律忽略；对不上的选择项也尽量沿用声明值，
        // 不在这一层终止协商——目标是把投票走到 PLAY。
        if (fields.isEmpty()) throw MalformedMessageException("能力选择为空")

        var events = inputEvents
        var vendors = inputVendors
        val uibc = fields["his_uibc_capability"]
        if (advertisedEvents.isNotEmpty() && uibc != null && uibc.lowercase() != "none") {
            val chosen = try {
                inputSelection(uibc)
            } catch (e: MalformedMessageException) {
                Pair(advertisedEvents, advertisedVendors)
            }
            events = chosen.first
            vendors = chosen.second
        } else if (advertisedEvents.isNotEmpty()) {
            events = advertisedEvents
            vendors = advertisedVendors
        }
        fields["his_media_capability"]?.let {
            // 扩展媒体能力本机不实现，选择了也不启用，但不因此终止。
        }
        fields["his_feature"]?.let {
            // 输入功能集只作记录。
        }

        var source = sourceDeviceType
        val deviceValue = fields["his_device_type"]
        var device: Map<String, Int>? = null
        if (deviceValue != null) {
            device = try {
                ParameterText.integerFields(deviceValue, DEVICE_FIELDS)
            } catch (e: MalformedMessageException) {
                null
            }
            source = device?.get("source_device_type") ?: source
        }

        val formats = fields["his_video_formats"]
        if (formats == null) {
            inputEvents = events
            inputVendors = vendors
            sourceDeviceType = source
            return
        }
        // 尺寸、帧率拿不到或超范围时用声明值兜底：宁可先出画面，也不要在这层终止。
        val video = try {
            ParameterText.integerFields(formats, VIDEO_FIELDS, ECHO_ONLY_VIDEO_FIELDS)
        } catch (e: MalformedMessageException) {
            emptyMap<String, Int>()
        }
        // 触摸坐标空间必须等于编码器真正吐出来的画面尺寸，否则 1:1 映射会被拉歪。
        // 所以这里以手机回报的 width/height 为准，只做防爆的合理上限，不再夹到声明值：
        // 手机不接受声明的竖屏尺寸时，回的什么尺寸我们就按什么尺寸建坐标。
        val width = (video["width"] ?: config.videoWidth).coerceIn(1, MAX_VIDEO_SIDE)
        val height = (video["height"] ?: config.videoHeight).coerceIn(1, MAX_VIDEO_SIDE)
        val fps = (video["fps"] ?: config.fps).coerceIn(1, config.fps)
        selection = VideoSelection(width, height, fps)
        inputEvents = events
        inputVendors = vendors
        sourceDeviceType = source
    }

    /**
     * SETUP 应答到达后生成媒体参数；声明了输入就必须有完整的输入选择和有效回控端口。
     * 只有可选的按键事件（媒体键）时例外：手机没给回控端口，只是这次不能发键。
     */
    fun mediaSetup(videoPort: Int, remoteControlPort: Int): MediaSetup {
        val chosen = selection ?: throw MalformedMessageException("SETUP 前缺少视频参数选择")
        // 回控端口或输入选择不完整时，只是这次没有反向触控，视频照常建立。
        val events = if (remoteControlPort in 1..65535) inputEvents else emptyList()
        return MediaSetup(chosen, videoPort, remoteControlPort, events, inputVendors, sourceDeviceType)
    }

    /**
     * 解析手机的输入选择，必须与声明完全一致（顺序可以不同），返回手机给出的顺序。
     * 可选的按键事件（媒体键）例外：可以不选；只选了其中一个时当作都没选。
     */
    private fun inputSelection(value: String): Pair<List<String>, List<String>> {
        val parts = value.split(";").toMutableList()
        if (parts.last().isEmpty()) parts.removeAt(parts.size - 1)
        val fields = HashMap<String, String>()
        for (part in parts) {
            val eq = part.indexOf('=')
            val name = if (eq >= 0) part.substring(0, eq) else part
            if (eq < 0 || name !in INPUT_SELECTION_FIELDS || name in fields) {
                throw MalformedMessageException("输入选择含未知、重复或格式错误的字段")
            }
            fields[name] = part.substring(eq + 1)
        }
        val generic = fields["generic_cap_list"]
        if (fields["input_category_list"] != "GENERIC" || generic == null) {
            throw MalformedMessageException("输入选择必须是已声明的 GENERIC 类别")
        }
        var events = if (generic.isEmpty()) emptyList() else generic.split(", ")
        if (events.toSet().size != events.size || events.any { it !in advertisedEvents }) {
            throw MalformedMessageException("输入选择含重复或未声明的事件")
        }
        if (!events.containsAll(requiredEvents)) throw MalformedMessageException("输入选择缺少已声明的事件")
        // 可选的按键事件只选了一半：当作没选，免得按下发得出去、抬起发不出去。
        if (!events.containsAll(optionalEvents)) events = events.filter { it !in optionalEvents }
        var vendors = emptyList<String>()
        fields["vendor_cap_list"]?.let { list ->
            vendors = list.split(", ")
            if (vendors.toSet().size != vendors.size || vendors.any { it !in advertisedVendors }) {
                throw MalformedMessageException("vendor 输入选择含重复或未声明的能力")
            }
        }
        if (vendors.toSet() != advertisedVendors.toSet()) throw MalformedMessageException("vendor 输入选择不完整")
        return events to vendors
    }

    private fun isAcceptedVersion(text: String): Boolean {
        val dot = text.indexOf('.')
        val intPart = if (dot >= 0) text.substring(0, dot) else text
        val fraction = if (dot >= 0) text.substring(dot + 1) else null
        if (intPart.isEmpty() || !intPart.all { it in '0'..'9' }) return false
        if (fraction != null && (fraction.isEmpty() || !fraction.all { it in '0'..'9' })) return false
        val value = BigDecimal(text)
        return value.compareTo(BigDecimal("1.0")) == 0 || value.compareTo(BigDecimal("1.1")) == 0
    }

    companion object {
        val TOUCH_EVENTS = listOf("left_point_down", "left_point_up", "left_move")
        val KEY_EVENTS = listOf("left_key_down", "left_key_up")
        const val TEXT_VENDOR = "input_content"
        /** 单边像素上限：只用来挡住明显错误的回报值，不参与画幅决策。 */
        private const val MAX_VIDEO_SIDE = 4096
        private val VIDEO_FIELDS = setOf(
            "codecs", "fps", "gop", "bitrate", "vbr-min", "vbr-max", "dpi",
            "scr-w", "scr-h", "width", "height", "color-standard",
        )
        /** 手机回显、本端不用的视频字段（GOP、码率）：格式不合规只忽略，不让协商因此失败。 */
        private val ECHO_ONLY_VIDEO_FIELDS = setOf("gop", "bitrate")
        private val DEVICE_FIELDS = setOf("device_type", "subtype", "source_device_type", "source_subtype")
        private val INPUT_SELECTION_FIELDS = setOf("input_category_list", "generic_cap_list", "vendor_cap_list")
    }
}

/** SETUP 应答 Transport 里的端口。 */
internal class TransportPorts(val serverPort: Int, val remoteControlPort: Int)

/**
 * 解析 SETUP 应答的 Transport：前缀只接受 `RTP/AVP/UDP` 或 `RTP/AVP/TCP`；字段只认
 * server_port、remotectl_port、rtcp_port、client_port 和 unicast。rtcp_port、remotectl_port
 * 可以是 -1（不启用）；server_port 必须是有效端口。
 */
internal fun parseTransport(value: String): TransportPorts {
    val parts = value.split(";")
    if (parts[0] != "RTP/AVP/UDP" && parts[0] != "RTP/AVP/TCP") {
        throw MalformedMessageException("SETUP 应答的 Transport 前缀不符")
    }
    val values = HashMap<String, Int>()
    for (i in 1 until parts.size) {
        val part = parts[i]
        if (part == "unicast") continue
        val eq = part.indexOf('=')
        val name = if (eq >= 0) part.substring(0, eq) else part
        if (eq < 0 || name !in TRANSPORT_FIELDS || name in values) {
            throw MalformedMessageException("SETUP 应答的 Transport 含未知或重复字段")
        }
        val text = part.substring(eq + 1)
        values[name] = if (text == "-1" && (name == "rtcp_port" || name == "remotectl_port")) {
            -1
        } else {
            val n = RtspParser.decimal(text, 5)
            if (n < 0 || n > 65535) throw MalformedMessageException("SETUP 应答的 Transport 端口不是有效整数")
            n.toInt()
        }
    }
    val server = values["server_port"] ?: 0
    if (server !in 1..65535) throw MalformedMessageException("SETUP 应答缺少有效的视频端口")
    val remote = values["remotectl_port"] ?: -1
    if (remote != -1 && remote !in 1..65535) throw MalformedMessageException("SETUP 应答的回控端口必须是 -1 或有效端口")
    return TransportPorts(server, remote)
}

private val TRANSPORT_FIELDS = setOf("server_port", "remotectl_port", "rtcp_port", "client_port")
