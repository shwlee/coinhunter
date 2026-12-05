"""Probe-only CPython trace and C++/Wasmtime hosts over the same JSONL transport."""
import json
import os
from pathlib import Path
import struct
import sys
import threading
import time
import uuid

ROOT = Path(__file__).resolve().parents[3]
MODE = sys.argv[1]
COLUMNS = int(sys.argv[2]) if len(sys.argv) > 2 else 20
ROWS = int(sys.argv[3]) if len(sys.argv) > 3 else 16
INSTANCE_ID = str(uuid.uuid4())


class BudgetExceeded(BaseException):
    pass


class TraceHost:
    def __init__(self):
        namespace = {}
        code = compile(Path(__file__).with_name("python_player.py").read_text(), "<stage4-player>", "exec")
        exec(code, namespace)
        self.player = namespace["Player"]()
        self.player.initialize(0, COLUMNS, ROWS)
        self.name = self.player.get_name()

    def move(self, request):
        deadline = time.perf_counter() + 0.5

        def trace(frame, event, argument):
            if frame.f_code.co_filename == "<stage4-player>":
                if time.perf_counter() >= deadline:
                    raise BudgetExceeded()
                return trace
            return None

        started = time.perf_counter()
        try:
            sys.settrace(trace)
            value = self.player.move_next(request)
            status = "ok"
        except BudgetExceeded:
            status, value = "timeout", -1
        except BaseException as error:
            status, value = "exception:" + type(error).__name__, -1
        finally:
            sys.settrace(None)
        return dict(status=status, direction=value, elapsedMs=(time.perf_counter() - started) * 1000,
                    calls=self.player.calls, saved=self.player.saved, constructions=self.player.constructions,
                    initializations=self.player.initializations, nameCalls=self.player.name_calls, allocationBytes=len(self.player.memory or b""))


class WasmHost:
    def __init__(self):
        sys.path.insert(0, str(ROOT / "artifacts/runner-stage4-tools/python-package"))
        import wasmtime
        self.wasmtime = wasmtime
        config = wasmtime.Config()
        config.epoch_interruption = True
        config.wasm_threads = False
        config.max_wasm_stack = 512 * 1024
        self.engine = wasmtime.Engine(config)
        self.store = wasmtime.Store(self.engine)
        self.store.set_limits(memory_size=32 * 1024 * 1024, instances=1, memories=1, tables=2)
        self.store.set_epoch_deadline(1)
        # No inherited argv/env/stdio or preopened directories/network descriptors.
        wasi = wasmtime.WasiConfig()
        self.store.set_wasi(wasi)
        linker = wasmtime.Linker(self.engine)
        linker.define_wasi()
        module_name = "cpp-stack-first.wasm" if MODE == "wasm-stack-first" else "cpp-player.wasm"
        module = wasmtime.Module.from_file(self.engine, str(ROOT / "artifacts/runner-stage4" / module_name))
        self.imports = [entry.module + "." + entry.name for entry in module.imports]
        self.instance = linker.instantiate(self.store, module)
        self.exports = self.instance.exports(self.store)
        self.exports["_initialize"](self.store)
        self.exports["initialize_player"](self.store, COLUMNS, ROWS)
        self.memory = self.exports["memory"]
        name_pointer = self.exports["get_name"](self.store)
        self.name = bytes(self.memory.read(self.store, name_pointer, name_pointer + 40)).split(b"\0")[0].decode()

    def move(self, request):
        operation = {"normal": 0, "loop": 1, "catch-loop": 2, "finally-loop": 3,
                     "native": 4, "recurse": 5, "allocate": 6, "read": 7, "cleanup": 8, "file": 9}.get(request["operation"], 0)
        values = request["map"] + request["items"]
        address = self.exports["input_buffer"](self.store)
        self.memory.write(self.store, struct.pack("<" + "i" * len(values), *values), address)
        before = self.exports["__stack_pointer"].value(self.store)
        self.store.set_epoch_deadline(1)
        timer = threading.Timer(0.5, self.engine.increment_epoch)
        started = time.perf_counter()
        timer.start()
        try:
            direction = self.exports["move_next"](self.store, operation, len(request["map"]), request["position"])
            status = "ok"
        except self.wasmtime.Trap as error:
            status = "timeout" if error.trap_code == self.wasmtime.TrapCode.INTERRUPT else "trap:" + str(error.trap_code)
            direction = -1
        finally:
            timer.cancel()
            timer.join()
        elapsed = (time.perf_counter() - started) * 1000
        after = self.exports["__stack_pointer"].value(self.store)
        if MODE in ("wasm-repair-stack", "wasm-stack-first") and status != "ok":
            # Restore only ABI scratch stack, NOT guest heap/player fields.
            self.exports["__stack_pointer"].set_value(self.store, before)
        self.store.set_epoch_deadline(1)
        result = {"status": status, "direction": direction, "elapsedMs": elapsed,
                  "stackBefore": before, "stackAfterTrap": after,
                  "stackAfterCleanup": self.exports["__stack_pointer"].value(self.store),
                  "memoryBytes": self.memory.data_len(self.store)}
        for key in ["calls", "saved", "constructions", "initializations", "outstanding_guards", "live_bytes", "last_buffer"]:
            result[key] = self.exports[key](self.store)
        return result


class BlockingImportHost:
    def __init__(self):
        sys.path.insert(0, str(ROOT / "artifacts/runner-stage4-tools/python-package"))
        import wasmtime
        config = wasmtime.Config()
        config.epoch_interruption = True
        self.engine = wasmtime.Engine(config)
        self.store = wasmtime.Store(self.engine)
        self.store.set_epoch_deadline(1)
        module = wasmtime.Module(self.engine, '(module (import "probe" "blocking" (func $block)) (func (export "run") call $block))')
        block = wasmtime.Func(self.store, wasmtime.FuncType([], []), lambda: time.sleep(2))
        self.run = wasmtime.Instance(self.store, module, [block]).exports(self.store)["run"]
        self.imports = ["probe.blocking (intentional negative fixture, not an allowed player import)"]

    def move(self, request):
        self.store.set_epoch_deadline(1)
        timer = threading.Timer(0.5, self.engine.increment_epoch)
        timer.start()
        try:
            self.run(self.store)
            return {"status": "returned-from-blocking-host"}
        finally:
            timer.cancel()
            timer.join()


host = TraceHost() if MODE == "trace" else BlockingImportHost() if MODE == "wasm-blocking-host" else WasmHost()
print(json.dumps({"ready": True, "name": getattr(host, "name", "host-import-probe"), "pid": os.getpid(), "instanceId": INSTANCE_ID,
                  "runtime": sys.version.split()[0], "mode": MODE,
                  "wasmImports": getattr(host, "imports", None)}), flush=True)
for line in sys.stdin:
    request = json.loads(line.lstrip("\ufeff"))
    if request["operation"] == "close":
        break
    result = host.move(request)
    print(json.dumps({**result, "callId": request["callId"], "pid": os.getpid(), "instanceId": INSTANCE_ID}), flush=True)
