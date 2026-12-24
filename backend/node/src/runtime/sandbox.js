import { performance } from 'node:perf_hooks';
import { getQuickJS } from 'quickjs-emscripten';
import { TURN_LIMIT_MS, ALGORITHM_MEMORY_LIMIT_BYTES, validateSource } from './policy.js';

// Prototype only exposes synchronous language built-ins, never Node host objects.
// All user property access and conversions stay inside the interruptible runtime.
export class AlgorithmSandbox {
  static async create(source, playerNumber, columns, rows, options = {}) {
    validateSource(source);
    const module = await getQuickJS();
    const sandbox = new AlgorithmSandbox(module, options);
    try {
      sandbox.load(source);
      const initialized = sandbox.invoke('initialize', [playerNumber, columns, rows]);
      if (initialized.status !== 'ok') sandbox.fail('initialize', 'initialize', initialized);
      const named = sandbox.invoke('getName', []);
      if (named.status !== 'ok') sandbox.fail('getName', 'getName', named);
      sandbox.name = named.value;
      return sandbox;
    } catch (error) {
      sandbox.dispose();
      throw error;
    }
  }

  constructor(module, { diagnostics = false, nowNs = process.hrtime.bigint } = {}) {
    this.diagnostics = diagnostics;
    this.runtime = module.newRuntime();
    this.runtime.setMemoryLimit(ALGORITHM_MEMORY_LIMIT_BYTES);
    this.runtime.setMaxStackSize(512 * 1024);
    this.context = this.runtime.newContext();
    this.nowNs = nowNs;
    const json = this.context.getProp(this.context.global, 'JSON');
    this.decodeInput = this.context.getProp(json, 'parse');
    json.dispose();
    this.deadline = Infinity;
    this.interrupted = false;
    this.logs = [];
    this.droppedLogs = 0;
    this.runtime.setInterruptHandler(() => {
      if (performance.now() >= this.deadline) this.interrupted = true;
      return this.interrupted;
    });
    const emit = this.context.newFunction('__emit', (...args) => {
      if (this.logs.length >= 30) {
        this.droppedLogs++;
        return;
      }
      // The guest wrapper passes bounded primitive strings only.
      const parts = args
        .slice(0, 8)
        .map((arg) =>
          this.context.typeof(arg) === 'string'
            ? this.context.getString(arg).slice(0, 512)
            : '[value]',
        );
      this.logs.push(parts.join(' ').slice(0, 1024));
    });
    this.context.setProp(this.context.global, '__emit', emit);
    emit.dispose();
    if (diagnostics) {
      // Capture trusted intrinsics before loading user code. This private guest
      // function never invokes message getters or stringifies thrown objects.
      const formatter = this.context.evalCode(
        `(() => {
        const own = Object.getOwnPropertyDescriptor;
        const apply = Reflect.apply;
        const slice = String.prototype.slice;
        return error => {
          let text = '';
          try {
            if (typeof error === 'string') text = error;
            else if (error !== null && (typeof error === 'object' || typeof error === 'function')) {
              const property = own(error, 'message');
              const data = property && own(property, 'value');
              if (data && typeof data.value === 'string') text = data.value;
            }
            return apply(slice, text, [0, 400]);
          } catch (_) { return ''; }
        };
      })()`,
        'validation.js',
      );
      this.errorFormatter = this.context.unwrapResult(formatter);
    }
  }

  fail(stage, label, result) {
    const error = new Error(
      `${label} 실패: ${result.status}${result.exceptionMessage ? ' · ' + result.exceptionMessage : ''}`,
    );
    // This flag is emitted only from a completed guest invocation, not a
    // transport, source-integrity or sandbox setup failure.
    error.initializationFailure = `${stage}:${result.status}`;
    if (this.diagnostics)
      error.validation = {
        stage,
        status: result.status,
        detail: result.exceptionMessage || '',
        logs: [...result.logs],
        droppedLogs: result.droppedLogs,
      };
    throw error;
  }

  exceptionMessage(error) {
    if (!this.errorFormatter) return '';
    // Called while run()'s original deadline/interrupt handler is still active.
    // Proxy descriptor traps are guest code and remain interruptible here.
    const formatted = this.context.callFunction(this.errorFormatter, this.context.undefined, error);
    try {
      return formatted.value && this.context.typeof(formatted.value) === 'string'
        ? this.context.getString(formatted.value)
        : '';
    } finally {
      formatted.error?.dispose();
      formatted.value?.dispose();
    }
  }

  run(operation) {
    this.logs = [];
    this.droppedLogs = 0;
    this.interrupted = false;
    const start = performance.now();
    this.deadline = start + TURN_LIMIT_MS;
    let result;
    try {
      result = operation();
      const elapsedMs = performance.now() - start;
      if (this.interrupted || elapsedMs > TURN_LIMIT_MS) {
        result.error?.dispose();
        result.value?.dispose();
        return {
          status: 'timeout',
          value: -1,
          elapsedMs,
          logs: this.logs,
          droppedLogs: this.droppedLogs,
        };
      }
      if (result.error) {
        // Do not dump untrusted error objects: getters/toJSON could execute more code.
        let exceptionMessage;
        try {
          exceptionMessage = this.exceptionMessage(result.error);
        } finally {
          result.error.dispose();
        }
        const finishedMs = performance.now() - start;
        const timedOut = this.interrupted || finishedMs > TURN_LIMIT_MS;
        return {
          status: timedOut ? 'timeout' : 'exception',
          value: -1,
          elapsedMs: finishedMs,
          logs: this.logs,
          droppedLogs: this.droppedLogs,
          ...(!timedOut && exceptionMessage ? { exceptionMessage } : {}),
        };
      }
      return {
        status: 'ok',
        handle: result.value,
        elapsedMs,
        logs: this.logs,
        droppedLogs: this.droppedLogs,
      };
    } finally {
      this.deadline = Infinity;
      this.interrupted = false;
    }
  }

  load(source) {
    // Compile in the global guest scope so user code cannot capture bootstrap
    // bindings such as the host log bridge or dispatch helpers.
    const compiled = this.run(() =>
      this.context.evalCode(
        '(function(module, exports) { "use strict";\n' + source + '\n})',
        'player.js',
      ),
    );
    if (compiled.status !== 'ok') this.fail('compile', '코드 컴파일', compiled);
    this.context.setProp(this.context.global, '__load', compiled.handle);
    compiled.handle.dispose();
    const bootstrap = `(() => {
      'use strict';
      const load = globalThis.__load;
      delete globalThis.__load;
      const emit = globalThis.__emit;
      delete globalThis.__emit;
      const apply = Reflect.apply;
      const stringifyPrimitive = String;
      const slice = String.prototype.slice;
      const prototype = Object.getPrototypeOf(function () {});
      Object.defineProperty(prototype, 'constructor', { value: undefined, writable: false, configurable: false });
      for (const key of ['eval', 'Function', 'Promise', 'WebAssembly', 'WeakRef', 'FinalizationRegistry']) {
        Object.defineProperty(globalThis, key, { value: undefined, writable: false, configurable: false });
      }
      const print = (...args) => {
        const parts = [];
        for (let i = 0; i < args.length && i < 8; i++) {
          const value = args[i];
          const type = typeof value;
          const text = value === null || ['string', 'number', 'boolean', 'undefined', 'bigint'].includes(type)
            ? stringifyPrimitive(value) : '[' + type + ']';
          parts[i] = apply(slice, text, [0, 512]);
        }
        emit(...parts);
      };
      Object.defineProperty(globalThis, 'debug', { value: Object.freeze({ print }), writable: false, configurable: false });
      const module = { exports: {} };
      load(module, module.exports);
      if (typeof module.exports !== 'function') throw new Error('module.exports must be a class');
      const player = new module.exports();
      const initialize = player.initialize;
      const getName = player.getName;
      const moveNext = player.moveNext;
      if (typeof initialize !== 'function') throw new Error('Required player method is missing: initialize');
      if (typeof getName !== 'function') throw new Error('Required player method is missing: getName');
      if (typeof moveNext !== 'function') throw new Error('Required player method is missing: moveNext');
      const dispatch = (operation, payload) => {
        const args = payload;
        if (operation === 'initialize') { apply(initialize, player, args); return 0; }
        if (operation === 'getName') {
          const name = apply(getName, player, []);
          if (typeof name !== 'string') throw new Error('Name must be a string');
          return apply(slice, name, [0, 40]);
        }
        throw new Error('Unknown preparation operation');
      };
      // The caller owns these handles. The user never receives this record.
      return { dispatch, player, moveNext };
    })()`;
    const loaded = this.run(() => this.context.evalCode(bootstrap, 'player.js'));
    if (loaded.status !== 'ok') this.fail('load', '코드 로딩', loaded);
    try {
      this.dispatch = this.context.getProp(loaded.handle, 'dispatch');
      this.player = this.context.getProp(loaded.handle, 'player');
      this.moveNext = this.context.getProp(loaded.handle, 'moveNext');
    } finally {
      loaded.handle.dispose();
    }
  }

  invoke(operation, payload) {
    if (!this.dispatch) throw new Error('알고리즘이 준비되지 않았습니다.');
    const preparing = performance.now();
    this.moveStart = this.moveEnd = null;
    const isMove = operation === 'moveNext';
    const command = isMove ? null : this.context.newString(operation);
    const input = this.context.newString(JSON.stringify(payload));
    let prepared;
    const args = [];
    try {
      prepared = this.run(() =>
        this.context.callFunction(this.decodeInput, this.context.undefined, input),
      );
      if (prepared.status !== 'ok')
        return {
          ...prepared,
          status: 'exception',
          value: -1,
          elapsedMs: 0,
          officialCall: this.officialCall(),
          inputPreparationMs: performance.now() - preparing,
          exceptionMessage: '알고리즘 입력 준비에 실패했습니다.',
        };
      // The JSON decoder returned a fresh, dense array owned by the runner.
      // Resolve its own argument handles before entering the execution budget.
      if (isMove) for (let i = 0; i < 3; i++) args.push(this.context.getProp(prepared.handle, i));
      const inputPreparationMs = performance.now() - preparing;
      const result = this.run(() => {
        if (!isMove)
          return this.context.callFunction(
            this.dispatch,
            this.context.undefined,
            command,
            prepared.handle,
          );
        this.moveStart = this.nowNs();
        try {
          return this.context.callFunction(this.moveNext, this.player, args);
        } finally {
          this.moveEnd = this.nowNs();
        }
      });
      if (isMove) result.officialCall = this.officialCall();
      if (result.status !== 'ok') return { ...result, inputPreparationMs };
      const handle = result.handle;
      try {
        const value =
          operation === 'getName'
            ? this.context.getString(handle)
            : this.context.typeof(handle) === 'number'
              ? this.context.getNumber(handle)
              : -99;
        const invalid = isMove && ![-1, 0, 1, 2, 3].includes(value);
        const { handle: unused, ...metadata } = result;
        return {
          ...metadata,
          status: invalid ? 'invalid-result' : 'ok',
          value: invalid ? -1 : value,
          inputPreparationMs,
        };
      } finally {
        handle.dispose();
      }
    } finally {
      for (const arg of args) arg.dispose();
      command?.dispose();
      input.dispose();
      prepared?.handle?.dispose();
    }
  }

  officialCall() {
    return {
      invoked: this.moveStart !== null,
      elapsedNs: this.moveEnd === null ? null : Number(this.moveEnd - this.moveStart),
      clockFrequencyHz: 1_000_000_000,
    };
  }

  dispose() {
    this.dispatch?.dispose();
    this.dispatch = null;
    this.moveNext?.dispose();
    this.moveNext = null;
    this.player?.dispose();
    this.player = null;
    this.decodeInput?.dispose();
    this.decodeInput = null;
    this.errorFormatter?.dispose();
    this.errorFormatter = null;
    this.context.dispose();
    this.runtime.dispose();
  }
}
