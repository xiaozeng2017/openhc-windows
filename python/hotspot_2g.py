"""起 2.4G 移动热点（车机侧）。PowerShell 5.1 调这几个 WinRT 异步 API 会抛
ComObject 无法转换的错，Python 的 winrt 绑定没有这个问题。
"""
import asyncio
import os
import sys

sys.path.insert(0, os.environ.get('HICAR_PYPATH') or os.path.dirname(os.path.abspath(__file__)))

from winrt.windows.networking.connectivity import NetworkInformation  # noqa: E402
from winrt.windows.networking.networkoperators import (  # noqa: E402
    NetworkOperatorTetheringAccessPointConfiguration,
    NetworkOperatorTetheringManager,
    TetheringWiFiBand,
)

SSID = os.environ.get('HICAR_SSID', 'OPENHC-HICAR')
PASS = os.environ.get('HICAR_PASS', 'openhc12345')
# 5GHz 是为了少丢包：2.4G 上邻居太挤，手机编码器一拥塞就整批丢普通帧。
# 要退回 2.4G 就把 HOTSPOT_BAND 设成 2g。
BAND = os.environ.get('HOTSPOT_BAND', '5g').lower()


async def main():
    profile = NetworkInformation.get_internet_connection_profile()
    if profile is None:
        print('NO_PROFILE')
        return
    manager = NetworkOperatorTetheringManager.create_from_connection_profile(profile)

    # 不再先 stop：手机等连接串的窗口只有十几秒，任何多余的等待都会把它拖到超时。
    config = NetworkOperatorTetheringAccessPointConfiguration()
    config.ssid = SSID
    config.passphrase = PASS
    try:
        config.band = (
            TetheringWiFiBand.FIVE_GIGAHERTZ if BAND.startswith('5')
            else TetheringWiFiBand.TWO_POINT_FOUR_GIGAHERTZ
        )
        print('BAND ' + BAND)
    except Exception as e:  # noqa: BLE001
        print('BAND_ERR: ' + str(e))
    try:
        await manager.configure_access_point_async(config)
        print('CONFIGURED')
    except Exception as e:  # noqa: BLE001
        print('CFG_ERR: ' + str(e))

    try:
        result = await manager.start_tethering_async()
        print('START: ' + str(result.status))
    except Exception as e:  # noqa: BLE001
        print('START_ERR: ' + str(e))

    print('STATE: ' + str(manager.tethering_operational_state))


asyncio.run(main())
