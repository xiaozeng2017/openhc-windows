import os
import sys

import qrcode

SRC = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'qr.txt')
DST = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'qr-live.png')

try:
    payload = open(SRC, encoding='utf-8').read().split('\n')[0].strip()
except OSError:
    sys.exit(1)

if not payload.startswith('hicar://'):
    sys.exit(2)

img = qrcode.QRCode(version=None, error_correction=qrcode.constants.ERROR_CORRECT_M, box_size=10, border=3)
img.add_data(payload)
img.make(fit=True)
pic = img.make_image(fill_color="black", back_color="white")
pic.save(DST)
print('saved', DST, pic.size, len(payload))
