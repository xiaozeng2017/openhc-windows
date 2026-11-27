"""车机侧 BLE 广播（core/nearby/README.md「BLE 广播与回连」）。

FDEE 服务下的 Service Data：01 01 01 03 <车型前3字节> 04 <后1字节> 10 <序列号>。
车型 00010001，序列号每 10 秒加 1（手机把序号变了的广播当成一次新发现）。
"""
import os
import sys
import time

sys.path.insert(0, os.environ.get('HICAR_PYPATH') or os.path.dirname(os.path.abspath(__file__)))

from winrt.windows.devices.bluetooth.advertisement import (  # noqa: E402
    BluetoothLEAdvertisementDataSection,
    BluetoothLEAdvertisementPublisher,
)
from winrt.windows.storage.streams import DataWriter  # noqa: E402

LOG = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'ble.log')
UUID_BYTES = bytes([0xEE, 0xFD])
PAYLOAD = bytearray([0x01, 0x01, 0x01, 0x03, 0x00, 0x01, 0x00, 0x04, 0x01, 0x10, 0x00])


def log(msg):
    line = time.strftime('[%H:%M:%S] ') + str(msg)
    print(line)
    try:
        with open(LOG, 'a', encoding='utf-8') as f:
            f.write(line + '\n')
    except OSError:
        pass


def build_section(sequence):
    data = UUID_BYTES + bytes(PAYLOAD[:-1]) + bytes([sequence])
    section = BluetoothLEAdvertisementDataSection()
    section.data_type = 0x16
    writer = DataWriter()
    writer.write_bytes(data)
    section.data = writer.detach_buffer()
    return section


def main():
    sequence = 0
    try:
        with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'ble.pid'), 'w', encoding='ascii') as f:
            f.write(str(os.getpid()))
    except OSError:
        pass
    try:
        publisher = BluetoothLEAdvertisementPublisher()
        publisher.advertisement.data_sections.append(build_section(sequence))
        publisher.start()
        log('BLE START status=' + str(publisher.status))
    except Exception as e:  # noqa: BLE001
        log('BLE FAIL ' + type(e).__name__ + ': ' + str(e))
        return 1

    while True:
        time.sleep(10)
        sequence = (sequence + 1) & 0xFF
        try:
            publisher.stop()
            publisher = BluetoothLEAdvertisementPublisher()
            publisher.advertisement.data_sections.append(build_section(sequence))
            publisher.start()
            log('BLE NEXT seq=' + str(sequence) + ' status=' + str(publisher.status))
        except Exception as e:  # noqa: BLE001
            log('BLE RESTART FAIL ' + type(e).__name__ + ': ' + str(e))


if __name__ == '__main__':
    sys.exit(main())
