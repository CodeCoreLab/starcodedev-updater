#!/usr/bin/env python3
import argparse
import base64
import json
from pathlib import Path
import re
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey, Ed25519PublicKey
from cryptography.hazmat.primitives.serialization import Encoding, PrivateFormat, PublicFormat, NoEncryption


def payload(m):
    return f"{m['tool_id']}\n{m['version']}\n{m['asset']}\n{m['sha256']}\n{m['size']}\n".encode()


def main():
    p = argparse.ArgumentParser()
    p.add_argument('--generate-key', action='store_true')
    p.add_argument('--private-key')
    p.add_argument('--public-key')
    p.add_argument('--manifest', type=Path)
    p.add_argument('--output', type=Path)
    a = p.parse_args()
    if a.generate_key:
        key = Ed25519PrivateKey.generate()
        private = key.private_bytes(Encoding.Raw, PrivateFormat.Raw, NoEncryption())
        public = key.public_key().public_bytes(Encoding.Raw, PublicFormat.Raw)
        print(json.dumps({'private': base64.b64encode(private).decode(), 'public': base64.b64encode(public).decode()}))
        return
    if not a.private_key or not a.manifest or not a.output:
        p.error('missing signing parameters')
    m = json.loads(a.manifest.read_text(encoding='utf-8'))
    if m.get('schema') != 1 or not re.fullmatch(r'\d+\.\d+\.\d+', m.get('version', '')):
        raise ValueError('invalid manifest')
    private = base64.b64decode(a.private_key, validate=True)
    public = base64.b64decode(a.public_key, validate=True)
    if len(private) != 32 or len(public) != 32:
        raise ValueError('invalid key length')
    key = Ed25519PrivateKey.from_private_bytes(private)
    if key.public_key().public_bytes(Encoding.Raw, PublicFormat.Raw) != public:
        raise ValueError('key pair mismatch')
    signature = key.sign(payload(m))
    Ed25519PublicKey.from_public_bytes(public).verify(signature, payload(m))
    a.output.write_text(base64.b64encode(signature).decode() + '\n', encoding='ascii')


if __name__ == '__main__':
    main()
