"""Trusted negative/positive fixtures, not a production Python language policy."""
import re
import time


class Player:
    def __init__(self):
        self.calls = 0
        self.saved = 0
        self.constructions = 1
        self.initializations = 0
        self.name_calls = 0
        self.memory = None

    def initialize(self, number, column, row):
        self.column = column
        self.initializations += 1

    def get_name(self):
        self.name_calls += 1
        return "stage4-python"

    def move_next(self, request):
        self.calls += 1
        operation = request["operation"]
        if operation == "loop":
            self.saved = 3
            while True:
                pass
        if operation == "catch-loop":
            self.saved = 3
            try:
                while True:
                    pass
            except BaseException:
                while True:
                    pass
        if operation == "finally-loop":
            self.saved = 3
            try:
                while True:
                    pass
            finally:
                while True:
                    pass
        if operation == "native":
            re.fullmatch(r"(a+)+$", "a" * 27 + "!")
            return 2
        if operation == "recurse":
            def recurse():
                return recurse()
            return recurse()
        if operation == "allocate":
            self.memory = bytearray(40 * 1024 * 1024)
            return 2
        if operation == "file":
            with open("artifacts/runner-stage4/probe-sentinel.txt") as handle:
                return int(handle.read() == "synthetic-stage4")
        if operation == "thread":
            import threading
            ran = []
            thread = threading.Thread(target=lambda: ran.append(True), daemon=True)
            thread.start()
            thread.join()
            return int(bool(ran))
        if operation == "socket":
            import socket
            with socket.socket():
                return 1
        if operation == "read":
            self.saved = sum(request["map"]) + request["position"] + sum(request["items"])
            return self.saved & 3
        return self.saved if self.saved == 3 else 2
