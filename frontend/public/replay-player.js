// Bounded replay windows, addressed by time for seeking and by frame index for
// sequential playback. Only recorded board/action state is rendered.
export class ReplayPlayer {
  constructor(loadPage, onFrame, onState, onError) {
    this.loadPage = loadPage;
    this.onFrame = onFrame;
    this.onState = onState;
    this.onError = onError;
    this.frames = [];
    this.duration = 0;
    this.total = 0;
    this.time = 0;
    this.playing = false;
    this.loading = false;
    this.generation = 0;
  }

  notify() {
    this.onState({
      time: this.time,
      duration: this.duration,
      playing: this.playing,
      loading: this.loading,
    });
  }

  validate(page) {
    if (
      !page.frames?.length ||
      !Number.isFinite(page.durationMs) ||
      page.durationMs < 0 ||
      !Number.isSafeInteger(page.totalFrames) ||
      page.totalFrames < 1 ||
      page.frames.some(
        (frame, i) =>
          !Number.isFinite(frame.timeMs) ||
          !frame.game ||
          (i &&
            (frame.index !== page.frames[i - 1].index + 1 ||
              frame.timeMs < page.frames[i - 1].timeMs)),
      )
    )
      throw new Error('재생 기록 형식이 올바르지 않습니다.');
    if (this.version != null && this.version !== page.resultVersion)
      throw new Error('공식 결과 버전이 변경되었습니다. 경기 화면을 다시 불러오세요.');
    this.version = page.resultVersion;
    this.duration = page.durationMs;
    this.total = page.totalFrames;
  }

  paint() {
    if (!this.frames.length) return;
    let frame = this.frames[0];
    for (const next of this.frames) {
      if (next.timeMs > this.time) break;
      frame = next;
    }
    const renderTime =
      frame.game.status === 'finished'
        ? frame.game.serverTime
        : frame.game.serverTime + Math.max(0, this.time - frame.timeMs);
    this.onFrame(frame.game, renderTime);
    this.notify();
  }

  async seek(time, resume = false) {
    const generation = ++this.generation;
    this.controller?.abort();
    const controller = new AbortController();
    this.controller = controller;
    this.playing = false;
    this.loading = true;
    this.notify();
    try {
      const page = await this.loadPage({ atMs: Math.max(0, time) }, controller.signal);
      if (generation !== this.generation) return;
      this.validate(page);
      this.frames = page.frames;
      this.time = Math.min(this.duration, Math.max(0, time));
      this.loading = false;
      this.paint();
      if (resume && this.time < this.duration) this.play();
    } catch (error) {
      if (generation !== this.generation || error.name === 'AbortError') return;
      this.loading = false;
      this.notify();
      this.onError(error);
    }
  }

  play() {
    if (this.loading || !this.frames.length) return;
    if (this.time >= this.duration) {
      void this.seek(0, true);
      return;
    }
    this.anchor = performance.now() - this.time;
    this.playing = true;
    this.notify();
  }

  pause() {
    this.playing = false;
    this.notify();
  }

  async nextWindow() {
    if (this.loading) return;
    const generation = this.generation;
    const controller = new AbortController();
    this.controller = controller;
    const tail = this.frames.at(-1);
    this.loading = true;
    this.notify();
    try {
      const page = await this.loadPage({ offset: tail.index + 1 }, controller.signal);
      if (generation !== this.generation) return;
      this.validate(page);
      if (page.frames[0].index !== tail.index + 1) throw new Error('재생 기록 순서가 끊겼습니다.');
      // Retain the last board for its real interval before the next frame.
      this.frames = [tail, ...page.frames];
      this.loading = false;
      this.anchor = performance.now() - this.time;
      this.notify();
    } catch (error) {
      if (generation !== this.generation || error.name === 'AbortError') return;
      this.loading = false;
      this.pause();
      this.onError(error);
    }
  }

  tick(now) {
    if (!this.playing || this.loading) return;
    const target = Math.max(this.time, Math.min(this.duration, now - this.anchor));
    const tail = this.frames.at(-1);
    if (target >= tail.timeMs && tail.index + 1 < this.total) {
      this.time = tail.timeMs;
      this.paint();
      void this.nextWindow();
      return;
    }
    this.time = target;
    this.paint();
    if (this.time >= this.duration) this.pause();
  }

  dispose() {
    this.generation++;
    this.controller?.abort();
    this.playing = false;
    this.loading = false;
  }
}
