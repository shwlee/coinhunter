import { assertRunnerContext, RunnerFault } from './contracts/validation.js';
import { JavaScriptRunner } from './javascript-runner.js';
import { CSharpRunner } from './csharp-runner.js';
import { CSharpResetRunner } from './csharp-reset-runner.js';

export class RunnerRegistry {
  #factories;
  constructor(entries) {
    this.#factories = new Map(entries);
  }
  get supportedLanguages() {
    return Object.freeze([...this.#factories.keys()]);
  }
  create(context) {
    assertRunnerContext(context);
    const factory = this.#factories.get(context.language);
    if (!factory) throw new RunnerFault('unavailable', 'initialize');
    return factory(context);
  }
}
export function createJavaScriptRegistry(options) {
  return new RunnerRegistry([['javascript', (context) => new JavaScriptRunner(context, options)]]);
}
// Explicit private candidate entry point; the default supported registry stays JS-only.
export function createCSharpCandidateRegistry({ javascript, csharp }) {
  return new RunnerRegistry([
    ['javascript', (context) => new JavaScriptRunner(context, javascript)],
    [
      'csharp',
      (context) =>
        csharp.resolveArtifact(context.artifact).reset
          ? new CSharpResetRunner(context, csharp)
          : new CSharpRunner(context, csharp),
    ],
  ]);
}
