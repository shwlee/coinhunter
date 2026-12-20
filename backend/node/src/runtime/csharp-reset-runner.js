import { EventEmitter } from 'node:events';
import { performance } from 'node:perf_hooks';
import { isDeepStrictEqual } from 'node:util';
import { directFailureTiming, PipeChannel } from './csharp-runner.js';
import { RunnerLifecycle } from './contracts/lifecycle.js';
import {
  assertOfficialCall,
  LOG_LIMITS,
  RunnerFault,
  TIMING_BOUNDARIES,
} from './contracts/validation.js';

const uuid = /^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/;
const token = /^[a-f0-9]{64}$/;
const fail = () => {
  throw new RunnerFault('protocol-error', 'move');
};

// Only the private lifetime owner can authorize an identity/endpoint change.
export class CSharpResetRunner extends EventEmitter {
  constructor(context, { resolveArtifact }) {
    super();
    this.lifecycle = new RunnerLifecycle(context);
    this.descriptor = resolveArtifact(context.artifact);
    const d = this.descriptor;
    if (
      d.gameId !== context.gameId ||
      d.playerId !== context.playerId ||
      d.runId !== context.runId ||
      !isDeepStrictEqual(d.artifact, context.artifact) ||
      context.artifact.adapterVersion !== 'csharp-reset-pipe-v3' ||
      !['csharp-policy-foundations-v1', 'csharp-policy-reset-v1'].includes(
        context.artifact.profileId,
      ) ||
      d.reset?.version !== 1 ||
      !Number.isSafeInteger(d.reset.maxResets) ||
      d.reset.maxResets < 1 ||
      d.reset.maxResets > 20 ||
      !Number.isSafeInteger(d.reset.preparationMs) ||
      d.reset.preparationMs < 500 ||
      d.reset.preparationMs > 30000 ||
      typeof d.endpoint !== 'string' ||
      typeof d.turnEndpoint !== 'string' ||
      !token.test(d.token) ||
      !token.test(d.turnToken)
    )
      throw new RunnerFault('unavailable', 'initialize');
    this.epoch = 0;
    this.resets = 0;
    this.seenHosts = new Set();
    this.seenInstances = new Set();
    this.seenEndpoints = new Set([d.turnEndpoint]);
    this.seenTokens = new Set([d.turnToken]);
  }
  get context() {
    return this.lifecycle.context;
  }
  get state() {
    return this.disabled ? 'disabled' : this.lifecycle.state;
  }
  get info() {
    return this.lifecycle.info;
  }
  get name() {
    return this.info?.name;
  }
  transition(state, data = {}) {
    this.emit('transition', { state, epoch: this.epoch, resets: this.resets, ...data });
  }
  turn(endpoint, secret) {
    if (typeof endpoint !== 'string' || !endpoint || !token.test(secret)) fail();
    return new PipeChannel({ ...this.descriptor, endpoint, token: secret }, this.context);
  }
  async initialize(input) {
    this.lifecycle.beginInitialize(input);
    try {
      this.channel = new PipeChannel(this.descriptor, this.context);
      const ready = await this.channel.request('initialize', input);
      if (
        ready.epoch !== 0 ||
        ready.turnEndpoint !== this.descriptor.turnEndpoint ||
        ready.turnToken !== this.descriptor.turnToken
      )
        fail();
      this.turnChannel = this.turn(ready.turnEndpoint, ready.turnToken);
      await this.turnChannel.connected;
      const info = this.lifecycle.completeInitialize(ready.info);
      this.seenHosts.add(info.hostId);
      this.seenInstances.add(info.instanceId);
      return info;
    } catch (error) {
      if (!['closing', 'closed'].includes(this.lifecycle.state))
        this.lifecycle.fail(
          error instanceof RunnerFault
            ? error
            : new RunnerFault('initialization-failed', 'initialize'),
        );
      await this.close().catch(() => {});
      throw error;
    }
  }
  result(value, request, before) {
    if (
      value.hostId !== this.info.hostId ||
      value.instanceId !== this.info.instanceId ||
      value.executionSettled !== true ||
      value.experimentalMemory != null
    )
      fail();
    return {
      contractVersion: 1,
      gameId: this.context.gameId,
      playerId: this.context.playerId,
      runId: this.context.runId,
      instanceId: value.instanceId,
      callId: request.callId,
      status: value.status,
      direction: value.direction,
      completion: value.status === 'timeout' ? 'interrupted' : 'returned',
      logs: value.logs,
      droppedLogs: value.droppedLogs,
      timings: {
        executionMs: value.executionMs,
        ...(value.officialCall != null && { officialCall: value.officialCall }),
        executionBoundary: TIMING_BOUNDARIES.dotNetCall,
        roundTripMs: performance.now() - before,
        inputPreparationMs: (value.inputPreparationMs ?? 0) + (value.requestEncodingMs ?? 0),
        responseProcessingMs: value.responseProcessingMs ?? 0,
        engineApplyDelayMs: null,
      },
    };
  }
  receipt(value, request, previous) {
    if (
      value?.version !== 1 ||
      !uuid.test(value.ticket) ||
      value.epoch !== this.epoch ||
      value.gameId !== this.context.gameId ||
      value.playerId !== this.context.playerId ||
      value.runId !== this.context.runId ||
      value.artifactId !== this.context.artifact.artifactId ||
      value.hostId !== previous.hostId ||
      value.instanceId !== previous.instanceId ||
      value.callId !== request.callId ||
      !['user', 'infrastructure'].includes(value.classification) ||
      typeof value.reason !== 'string' ||
      typeof value.canReset !== 'boolean' ||
      typeof value.cleanupConfirmed !== 'boolean' ||
      typeof value.executionSettled !== 'boolean' ||
      typeof value.callStarted !== 'boolean' ||
      value.resets !== this.resets ||
      (value.canReset && (!value.cleanupConfirmed || !value.executionSettled)) ||
      (value.classification === 'user' &&
        (!['exception', 'operation-limit'].includes(value.status) ||
          !Number.isFinite(value.executionMs) ||
          value.executionMs < 0))
    )
      fail();
    if (value.officialCall != null) {
      if (!Number.isFinite(value.executionMs)) fail();
      assertOfficialCall(value.officialCall, value.executionMs);
    }
    return value;
  }
  async move(request) {
    this.lifecycle.beginMove(request);
    const before = performance.now();
    const previous = this.info;
    const epoch = this.epoch;
    try {
      const value = await this.turnChannel.request('move', request);
      const result = this.result(value, request, before);
      this.lifecycle.completeMove(result);
      return result;
    } catch (error) {
      const direct = directFailureTiming(error, previous, request.callId);
      const observed = (fault) => {
        if (direct && fault instanceof RunnerFault) Object.assign(fault, direct);
        return fault;
      };
      observed(error);
      if (this.closed || this.state === 'closing' || this.state === 'closed') throw error;
      if (
        !(error instanceof RunnerFault) ||
        !['host-exited', 'unresponsive'].includes(error.code)
      ) {
        throw await this.disableFault(
          observed(
            error instanceof RunnerFault ? error : new RunnerFault('protocol-error', 'move'),
          ),
          request.callId,
        );
      }
      const raw = error.hostFailure;
      if (
        raw &&
        (raw.hostId !== previous.hostId ||
          raw.instanceId !== previous.instanceId ||
          raw.logicalCallId !== request.callId)
      ) {
        throw await this.disableFault(new RunnerFault('protocol-error', 'move'), request.callId);
      }
      let decision;
      try {
        decision = this.receipt(
          await this.channel.request('failure', {
            epoch,
            hostId: previous.hostId,
            instanceId: previous.instanceId,
            callId: request.callId,
          }),
          request,
          previous,
        );
      } catch (failure) {
        if (this.closed) throw observed(failure);
        throw await this.disableFault(
          observed(
            failure instanceof RunnerFault ? failure : new RunnerFault('protocol-error', 'move'),
          ),
          request.callId,
        );
      }
      // Both receipts originate from the same settled call. Preserve a single
      // valid observation, and withhold the total if concrete observations disagree.
      const parentCall = decision.officialCall;
      const directCall = direct?.officialCall;
      let officialCall = parentCall ?? directCall;
      const officialExecutionMs = decision.executionMs ?? direct?.officialExecutionMs;
      if (parentCall && directCall) {
        if (
          parentCall.invoked !== directCall.invoked ||
          parentCall.clockFrequencyHz !== directCall.clockFrequencyHz ||
          (parentCall.elapsedNs !== null &&
            directCall.elapsedNs !== null &&
            parentCall.elapsedNs !== directCall.elapsedNs)
        )
          officialCall = undefined;
        else if (parentCall.elapsedNs === null) officialCall = directCall;
      }
      if (officialCall) {
        try {
          assertOfficialCall(officialCall, officialExecutionMs);
        } catch {
          officialCall = undefined;
        }
      }
      if (this.closed || this.state === 'closing' || this.state === 'closed')
        throw Object.assign(new RunnerFault('cancelled', 'move'), {
          officialCall,
          officialExecutionMs,
        });
      if (!decision.cleanupConfirmed || !decision.executionSettled) {
        this.transition('failed', { callId: request.callId, reason: 'cleanup-unconfirmed' });
        throw Object.assign(new RunnerFault('unresponsive', 'close'), {
          officialCall,
          officialExecutionMs,
        });
      }
      const runtime = decision.runtime;
      let result;
      if (decision.classification === 'user' && decision.executionSettled) {
        const userLogs = runtime?.logs || [];
        const logs = userLogs.slice(0, LOG_LIMITS.lines - 1);
        const droppedLogs = (runtime?.droppedLogs ?? 0) + userLogs.length - logs.length;
        logs.push(
          `[실행기] ${runtime?.message || decision.reason}`.slice(0, LOG_LIMITS.lineCharacters),
        );
        result = this.result(
          {
            status: 'exception',
            direction: -1,
            instanceId: previous.instanceId,
            hostId: previous.hostId,
            executionSettled: true,
            executionMs: decision.executionMs,
            officialCall,
            logs,
            droppedLogs,
          },
          request,
          before,
        );
        this.lifecycle.completeMove(result);
      }
      this.turnChannel.fail(new RunnerFault('cancelled', 'close'));
      this.lifecycle.beginReset(previous.hostId, previous.instanceId, request.callId);
      if (decision.canReset) {
        this.transition('resetting', {
          callId: request.callId,
          reason: decision.reason,
          previousHostId: previous.hostId,
          previousInstanceId: previous.instanceId,
          classification: decision.classification,
          status: decision.status,
          runtime,
        });
        this.resetWork = this.reset(decision, previous);
        this.resetting = this.resetWork.catch(async (failure) => {
          if (!this.closed && this.state === 'resetting') {
            try {
              await this.disableFault(
                failure instanceof RunnerFault
                  ? failure
                  : new RunnerFault('protocol-error', 'move'),
                request.callId,
              );
            } catch {
              this.transition('failed', { callId: request.callId, reason: 'cleanup-unconfirmed' });
            }
          }
        });
      } else {
        this.lifecycle.disable();
        this.transition('disabled', {
          callId: request.callId,
          reason: decision.disabledReason || decision.reason,
          classification: decision.classification,
          status: decision.status,
          runtime,
        });
      }
      if (result) return result;
      const unavailable = new RunnerFault('unavailable', 'move');
      unavailable.playerRecovery = {
        state: this.state,
        reason: decision.reason,
        classification: 'infrastructure',
        callStarted: decision.callStarted || officialCall?.invoked === true,
        officialCall,
        officialExecutionMs,
      };
      throw unavailable;
    }
  }
  async reset(decision, previous) {
    const value = await this.channel.request('reset', {
      epoch: decision.epoch,
      hostId: previous.hostId,
      instanceId: previous.instanceId,
      ticket: decision.ticket,
      afterCallId: decision.callId,
    });
    if (this.closed || this.state !== 'resetting') return;
    if (
      value.version !== 1 ||
      value.ticket !== decision.ticket ||
      value.epoch !== this.epoch + 1 ||
      value.afterCallId !== decision.callId
    )
      fail();
    if (value.state === 'disabled') {
      if (value.reason === 'cleanup-unconfirmed') {
        this.transition('failed', { callId: decision.callId, reason: value.reason });
        throw new RunnerFault('unresponsive', 'close');
      }
      this.epoch = value.epoch;
      this.resets++;
      this.lifecycle.disable();
      this.transition('disabled', {
        callId: decision.callId,
        reason: value.reason,
        runtime: value.runtime,
      });
      return;
    }
    if (
      value.state !== 'ready' ||
      value.previousHostId !== previous.hostId ||
      value.previousInstanceId !== previous.instanceId ||
      value.resets !== this.resets + 1 ||
      value.resets > this.descriptor.reset.maxResets ||
      !Number.isFinite(value.preparationMs) ||
      value.preparationMs < 0 ||
      this.seenEndpoints.has(value.turnEndpoint) ||
      this.seenTokens.has(value.turnToken) ||
      this.seenHosts.has(value.info?.hostId) ||
      this.seenInstances.has(value.info?.instanceId)
    )
      fail();
    const next = this.turn(value.turnEndpoint, value.turnToken);
    try {
      await next.connected;
      if (this.closed || this.state !== 'resetting') {
        next.fail(new RunnerFault('cancelled', 'close'));
        return;
      }
      this.lifecycle.completeReset(
        value.info,
        previous.hostId,
        previous.instanceId,
        decision.callId,
      );
    } catch (error) {
      next.fail(new RunnerFault('cancelled', 'close'));
      throw error;
    }
    this.turnChannel = next;
    this.epoch = value.epoch;
    this.resets = value.resets;
    this.seenHosts.add(this.info.hostId);
    this.seenInstances.add(this.info.instanceId);
    this.seenEndpoints.add(value.turnEndpoint);
    this.seenTokens.add(value.turnToken);
    this.transition('ready', {
      afterCallId: decision.callId,
      hostId: this.info.hostId,
      instanceId: this.info.instanceId,
      preparationMs: value.preparationMs,
    });
  }
  async disableFault(fault, callId) {
    try {
      await this.close();
    } catch (error) {
      if (fault.officialCall)
        Object.assign(error, {
          officialCall: fault.officialCall,
          officialExecutionMs: fault.officialExecutionMs,
        });
      throw error;
    }
    this.disabled = true;
    this.transition('disabled', { callId, reason: fault.code, classification: 'infrastructure' });
    fault.playerRecovery = {
      state: 'disabled',
      reason: fault.code,
      classification: 'infrastructure',
      callStarted: false,
    };
    return fault;
  }
  close() {
    if (this.closed) return this.closed;
    this.lifecycle.beginClose();
    this.closed = (async () => {
      try {
        const receipt = this.channel
          ? await this.channel.request('close', {})
          : { contractVersion: 1, runId: this.context.runId, resourcesReleased: true };
        this.channel?.fail(new RunnerFault('cancelled', 'close'));
        await this.resetWork?.catch(() => {});
        this.lifecycle.confirmClosed(receipt);
        return receipt;
      } finally {
        this.channel?.fail(new RunnerFault('cancelled', 'close'));
        this.turnChannel?.fail(new RunnerFault('cancelled', 'close'));
      }
    })();
    return this.closed;
  }
}
