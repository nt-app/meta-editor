"""Generates the encrypted PDF fixtures used by PdfTests.

Requires: pip install pypdf cryptography
Usage:    python generate_pdf_fixtures.py <output-directory>
"""

import os
import sys

from pypdf import PdfWriter


def build(path: str, algorithm: str, user_password: str = "") -> None:
    writer = PdfWriter()
    writer.add_blank_page(width=200, height=200)
    writer.add_metadata({
        "/Title": "Encrypted title",
        "/Author": "Alice",
        "/Producer": "pypdf fixture",
    })
    writer.encrypt(user_password=user_password, owner_password="owner-secret", algorithm=algorithm)
    with open(path, "wb") as handle:
        writer.write(handle)


def main() -> None:
    out = sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(os.path.abspath(__file__))
    build(os.path.join(out, "rc4-40.pdf"), "RC4-40")
    build(os.path.join(out, "rc4-128.pdf"), "RC4-128")
    build(os.path.join(out, "aes-128.pdf"), "AES-128")
    build(os.path.join(out, "aes-256.pdf"), "AES-256")
    build(os.path.join(out, "user-password.pdf"), "AES-256", user_password="open-me")


if __name__ == "__main__":
    main()
