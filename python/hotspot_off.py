import asyncio
import sys

sys.path.insert(0, os.environ.get('HICAR_PYPATH') or os.path.dirname(os.path.abspath(__file__)))

from winrt.windows.networking.connectivity import NetworkInformation  # noqa: E402
from winrt.windows.networking.networkoperators import NetworkOperatorTetheringManager  # noqa: E402


async def main():
    profile = NetworkInformation.get_internet_connection_profile()
    if profile is None:
        print('OFF SKIP no profile')
        return
    manager = NetworkOperatorTetheringManager.create_from_connection_profile(profile)
    try:
        await manager.stop_tethering_async()
        print('OFF OK')
    except Exception as e:  # noqa: BLE001
        print('OFF ERR: ' + str(e))


asyncio.run(main())
