#!/usr/bin/env python3

import secrets
import string

PREFIX="Lunarium.RPC"
SEPARATOR='.'
LENGTH=32

def gen() -> str:
    alphabet = string.ascii_letters + string.digits
    random_part = "".join(secrets.choice(alphabet) for _ in range(LENGTH))
    return f"{PREFIX}{SEPARATOR}{random_part}"

if __name__ == "__main__":
    print(gen())