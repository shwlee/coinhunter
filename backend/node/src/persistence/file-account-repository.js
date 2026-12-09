import { randomUUID } from 'node:crypto';
import { copyFile, mkdir, open, readFile, writeFile, rename, unlink } from 'node:fs/promises';
import { dirname, join, resolve } from 'node:path';
import { fail } from './errors.js';
import { FileSourceStore } from './file-source-store.js';
import { withCopySpace } from './disk-space.js';
import { withFileLock } from './file-lock.js';

function identityKey(identity) {
  if (
    !identity ||
    typeof identity.provider !== 'string' ||
    !/^[a-z][a-z0-9-]{0,31}$/.test(identity.provider) ||
    identity.provider === 'mock' ||
    typeof identity.subject !== 'string' ||
    !identity.subject ||
    identity.subject.length > 255 ||
    identity.subject.trim() !== identity.subject
  )
    throw fail(400, '인증 제공자와 신원 식별자를 확인하세요.');
  return { provider: identity.provider, subject: identity.subject };
}
function identityEmail(email) {
  const value = typeof email === 'string' ? email.trim().toLowerCase() : '';
  if (!/^[^\s@]+@[^\s@]+$/.test(value) || value.length > 320)
    throw fail(400, '인증 이메일을 확인하세요.');
  return value;
}
const sameIdentity = (a, b) => a.provider === b.provider && a.subject === b.subject;
function identityAccount(data, key) {
  const links = (data.identities || []).filter((link) => sameIdentity(link, key));
  if (links.length > 1) throw fail(503, '중복된 인증 신원 연결을 확인하세요.');
  if (!links.length) return null;
  const user = data.users.find((user) => user.id === links[0].userId);
  if (!user) throw fail(503, '인증 신원에 연결된 계정을 찾을 수 없습니다.');
  return user;
}
function ownedAlgorithm(data, ownerId, id) {
  return data.algorithms.find((item) => item.ownerId === ownerId && item.id === id);
}
function activeAlgorithm(data, ownerId, id) {
  const item = ownedAlgorithm(data, ownerId, id);
  if (!item || item.deletedAt != null) throw fail(404, '알고리즘을 찾을 수 없습니다.');
  return item;
}

// One serving process plus local maintenance commands: lock the whole read/modify/write transaction.
export class FileAccountRepository {
  #lease = null;
  constructor(
    file = resolve(process.env.ACCOUNTS_FILE || 'data/accounts/store.json'),
    sources = new FileSourceStore(
      process.env.ALGORITHM_SOURCE_DIR || join(dirname(file), 'sources'),
    ),
  ) {
    this.file = resolve(file);
    this.sources = sources;
    this.queue = Promise.resolve();
    this.migrated = false;
    this.openSourceCounts = new Map();
    this.retiredSources = new Set();
  }
  async read() {
    try {
      return JSON.parse(await readFile(this.file, 'utf8'));
    } catch (error) {
      if (error.code !== 'ENOENT') throw error;
      return { users: [], algorithms: [], history: [], identities: [] };
    }
  }
  async #write(data) {
    if (!this.#lease) throw fail(503, '계정 저장소 잠금 없이 저장할 수 없습니다.');
    await this.#lease.assertOwned();
    await mkdir(dirname(this.file), { recursive: true });
    const temporary = `${this.file}.${process.pid}.${randomUUID()}.tmp`;
    try {
      await writeFile(temporary, JSON.stringify(data), { encoding: 'utf8', flag: 'wx' });
      await this.#lease.assertOwned();
      await rename(temporary, this.file);
    } finally {
      await unlink(temporary).catch(() => {});
    }
  }
  async #migrateInlineSources() {
    if (this.migrated) return;
    const data = await this.read();
    const written = [];
    try {
      for (const item of [...data.algorithms, ...(data.history || [])]) {
        if (typeof item.source !== 'string') continue;
        const key = await this.sources.put(item.source);
        written.push(key);
        item.sourceKey = key;
        delete item.source;
      }
      if (written.length) await this.#write(data);
      this.migrated = true;
    } catch (error) {
      await Promise.all(written.map((key) => this.sources.delete(key).catch(() => {})));
      throw error;
    }
  }
  enqueue(operation) {
    const job = this.queue.then(() =>
      withFileLock(this.file, async (lease) => {
        this.#lease = lease;
        try {
          await this.#migrateInlineSources();
          return await operation();
        } finally {
          this.#lease = null;
        }
      }),
    );
    this.queue = job.catch(() => {});
    return job;
  }
  inspect(select) {
    return this.enqueue(async () => select(await this.read()));
  }
  change(update) {
    return this.enqueue(async () => {
      const data = await this.read();
      const result = await update(data);
      await this.#write(data);
      return result;
    });
  }
  login(email) {
    return this.change((data) => {
      // Development email login must never select an externally linked account.
      let user = data.users.find(
        (u) => u.email === email && !(data.identities || []).some((link) => link.userId === u.id),
      );
      if (!user) {
        user = {
          id: randomUUID(),
          email,
          role: 'user',
          active: true,
        };
        data.users.push(user);
      }
      if (!user.active) throw fail(403, '이용이 중지된 계정입니다.');
      return user;
    });
  }
  findByIdentity(provider, subject) {
    const key = identityKey({ provider, subject });
    return this.inspect((data) => identityAccount(data, key));
  }
  loginIdentity(identity, { allowCreate = false } = {}) {
    const key = identityKey(identity),
      email = identityEmail(identity.email);
    return this.change((data) => {
      let user = identityAccount(data, key);
      if (user) {
        if (!user.active) throw fail(403, '이용이 중지된 계정입니다.');
        user.email = email;
        return user;
      }
      if (allowCreate !== true)
        throw fail(403, '연결된 계정이 없습니다. 가입 또는 계정 연결이 필요합니다.');
      // Email is display metadata, never a key for merging existing accounts.
      user = { id: randomUUID(), email, role: 'user', active: true };
      data.users.push(user);
      data.identities ??= [];
      data.identities.push({ ...key, userId: user.id, createdAt: new Date().toISOString() });
      return user;
    });
  }
  linkIdentity(userId, identity) {
    const key = identityKey(identity);
    return this.change((data) => {
      const user = data.users.find((user) => user.id === userId);
      if (!user) throw fail(404, '연결할 계정을 찾을 수 없습니다.');
      if (!user.active) throw fail(403, '이용이 중지된 계정입니다.');
      const existing = identityAccount(data, key);
      if (existing && existing.id !== userId)
        throw fail(409, '이미 다른 계정에 연결된 인증 신원입니다.');
      if (existing) return user;
      if (
        (data.identities || []).some(
          (link) => link.userId === userId && link.provider === key.provider,
        )
      )
        throw fail(409, '이 계정에는 해당 제공자의 인증 신원이 이미 연결되어 있습니다.');
      data.identities ??= [];
      data.identities.push({ ...key, userId, createdAt: new Date().toISOString() });
      return user;
    });
  }
  bootstrapAdmin(email, { provider } = {}) {
    const normalized = typeof email === 'string' ? email.trim().toLowerCase() : '';
    if (!/^[^\s@]+@[^\s@]+$/.test(normalized) || normalized.length > 320)
      throw fail(400, '관리자 이메일을 확인하세요.');
    if (provider !== undefined && !['mock', 'google'].includes(provider))
      throw fail(400, '관리자 로그인 방식은 mock 또는 google이어야 합니다.');
    return this.change((data) => {
      const matches = data.users.filter((user) => {
        if (user.email !== normalized) return false;
        const links = (data.identities || []).filter((link) => link.userId === user.id);
        return (
          provider === undefined ||
          (provider === 'mock' ? !links.length : links.some((link) => link.provider === provider))
        );
      });
      if (matches.length > 1)
        throw fail(
          409,
          '같은 이메일의 계정이 여러 개입니다. 로그인 방식을 지정하거나 admin:grant에서 계정 ID를 선택하세요.',
        );
      let user = matches[0];
      if (!user && provider === 'google')
        throw fail(
          404,
          '등록된 Google 계정이 없습니다. 먼저 Google 로그인 후 계정 ID를 확인하세요.',
        );
      const current = data.users.find((user) => user.active && user.role === 'admin');
      if (current) {
        if (user?.active && user.role === 'admin') return user;
        throw fail(
          409,
          '활성 관리자가 이미 있습니다. 관리자 화면 또는 admin:grant에서 대상 계정 ID를 지정하세요.',
        );
      }
      if (!user) {
        user = { id: randomUUID(), email: normalized, role: 'admin', active: true };
        data.users.push(user);
      } else Object.assign(user, { role: 'admin', active: true });
      return user;
    });
  }
  grantAdmin(userId) {
    if (typeof userId !== 'string' || !/^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/.test(userId))
      throw fail(400, '관리자 권한을 부여할 계정 ID를 확인하세요.');
    return this.change((data) => {
      const user = data.users.find((entry) => entry.id === userId);
      if (!user) throw fail(404, '대상 계정을 찾을 수 없습니다.');
      if (!user.active) throw fail(409, '이용 중지 계정은 관리자 화면에서 먼저 이용을 허용하세요.');
      user.role = 'admin';
      return user;
    });
  }
  user(id) {
    return this.inspect((data) => data.users.find((u) => u.id === id && u.active));
  }
  listUsers() {
    return this.inspect((data) =>
      data.users.map((user) => {
        const providers = [
          ...new Set(
            (data.identities || [])
              .filter((link) => link.userId === user.id)
              .map((link) => link.provider),
          ),
        ];
        return { ...user, authProviders: providers.length ? providers : ['mock'] };
      }),
    );
  }
  list(ownerId) {
    return this.inspect((data) =>
      data.algorithms
        .filter((a) => a.ownerId === ownerId && a.deletedAt == null)
        .map(({ sourceKey, ...metadata }) => metadata),
    );
  }
  get(ownerId, id) {
    return this.inspect(async (data) => {
      const item = activeAlgorithm(data, ownerId, id);
      const { sourceKey, ...metadata } = item;
      return { ...metadata, source: await this.sources.get(sourceKey) };
    });
  }
  metadata(ownerId, id) {
    return this.inspect((data) => {
      const item = activeAlgorithm(data, ownerId, id);
      const { sourceKey, ...metadata } = item;
      return metadata;
    });
  }
  sourcePath(ownerId, id) {
    return this.inspect((data) => {
      const item = activeAlgorithm(data, ownerId, id);
      return this.sources.path(item.sourceKey);
    });
  }
  openSource(ownerId, id) {
    return this.inspect(async (data) => {
      const item = activeAlgorithm(data, ownerId, id);
      const key = item.sourceKey;
      const handle = await open(this.sources.path(key), 'r');
      this.openSourceCounts.set(key, (this.openSourceCounts.get(key) || 0) + 1);
      const { sourceKey, ...metadata } = item;
      let released = false;
      return {
        metadata,
        handle,
        release: async () => {
          if (released) return;
          released = true;
          try {
            await handle.close();
          } finally {
            const remaining = this.openSourceCounts.get(key) - 1;
            if (remaining) this.openSourceCounts.set(key, remaining);
            else {
              this.openSourceCounts.delete(key);
              if (this.retiredSources.delete(key)) await this.sources.delete(key).catch(() => {});
            }
          }
        },
      };
    });
  }
  async retireSource(key) {
    if (this.openSourceCounts.has(key)) this.retiredSources.add(key);
    else await this.sources.delete(key).catch(() => {});
  }
  snapshotSource(ownerId, id, destination, expectedRevision) {
    return this.inspect(async (data) => {
      const item = ownedAlgorithm(data, ownerId, id);
      if (!item || item.deletedAt != null)
        throw Object.assign(
          fail(404, '선택한 저장 알고리즘을 사용할 수 없습니다. 다른 코드를 선택하세요.'),
          {
            matchCode: 'match_algorithm_unavailable',
          },
        );
      if (expectedRevision !== undefined && item.revision !== expectedRevision)
        throw Object.assign(
          fail(409, '선택한 알고리즘이 수정되었습니다. 최신 코드를 다시 선택하세요.'),
          {
            matchCode: 'match_algorithm_changed',
          },
        );
      await withCopySpace(this.sources.path(item.sourceKey), dirname(destination), () =>
        copyFile(this.sources.path(item.sourceKey), destination),
      );
      return destination;
    });
  }
  history(ownerId) {
    return this.inspect((data) =>
      (data.history || [])
        .filter((entry) => entry.ownerId === ownerId)
        .sort((a, b) => b.playedAt.localeCompare(a.playedAt))
        .map(({ sourceKey, ownerId: omittedOwner, ...metadata }) => metadata),
    );
  }
  historyEntry(ownerId, id) {
    return this.inspect(async (data) => {
      const entry = (data.history || []).find((item) => item.ownerId === ownerId && item.id === id);
      if (!entry) throw fail(404, '경기 기록을 찾을 수 없습니다.');
      const { sourceKey, ...metadata } = entry;
      return { ...metadata, source: await this.sources.get(sourceKey) };
    });
  }
  historySourcePath(ownerId, id) {
    return this.inspect((data) => {
      const entry = (data.history || []).find((item) => item.ownerId === ownerId && item.id === id);
      if (!entry) throw fail(404, '경기 기록을 찾을 수 없습니다.');
      return this.sources.path(entry.sourceKey);
    });
  }
  async recordMatch(ownerId, entry) {
    if (typeof entry.source !== 'string' && typeof entry.sourcePath !== 'string')
      throw fail(400, '알고리즘 코드가 필요합니다.');
    let staged;
    try {
      return await this.change(async (data) => {
        staged = entry.sourcePath
          ? await this.sources.putFile(entry.sourcePath)
          : await this.sources.put(entry.source);
        data.history ||= [];
        const { source, sourcePath, ...metadata } = entry;
        const record = {
          id: randomUUID(),
          ownerId,
          playedAt: new Date().toISOString(),
          ...metadata,
          sourceKey: staged,
        };
        data.history.push(record);
        return { ...record, source };
      });
    } catch (error) {
      if (staged) await this.sources.delete(staged).catch(() => {});
      throw error;
    }
  }
  async save(ownerId, id, input, sourcePath = null, validation = null) {
    if (
      typeof input.name !== 'string' ||
      !input.name.trim() ||
      input.name.trim().length > 80 ||
      (typeof input.source !== 'string' && typeof sourcePath !== 'string')
    )
      throw fail(400, '이름은 1~80자, 코드는 문자열로 입력하세요.');
    let staged;
    let previous;
    try {
      const result = await this.change(async (data) => {
        if (!data.users.some((user) => user.id === ownerId && user.active))
          throw fail(403, '이용이 중지된 계정입니다.');
        let item;
        if (id) {
          item = activeAlgorithm(data, ownerId, id);
          if (input.revision !== item.revision)
            throw fail(409, '다른 창에서 저장했습니다. 새 이름으로 저장하거나 다시 열어 주세요.');
          previous = item.sourceKey;
        } else {
          item = {
            id: randomUUID(),
            ownerId,
            language: 'javascript',
            revision: 0,
            createdAt: new Date().toISOString(),
          };
          data.algorithms.push(item);
        }
        staged = sourcePath
          ? await this.sources.putFile(sourcePath)
          : await this.sources.put(input.source);
        Object.assign(item, {
          name: input.name.trim(),
          sourceKey: staged,
          revision: item.revision + 1,
          updatedAt: new Date().toISOString(),
        });
        if (validation) item.validation = validation;
        else delete item.validation;
        const { sourceKey, ...metadata } = item;
        return { ...metadata, ...(sourcePath ? {} : { source: input.source }) };
      });
      if (previous) await this.retireSource(previous);
      return result;
    } catch (error) {
      if (staged) await this.sources.delete(staged).catch(() => {});
      throw error;
    }
  }
  softDelete(ownerId, id, expectedRevision) {
    return this.change((data) => {
      if (!data.users.some((user) => user.id === ownerId && user.active))
        throw fail(403, '이용이 중지된 계정입니다.');
      const item = ownedAlgorithm(data, ownerId, id);
      if (!item) throw fail(404, '알고리즘을 찾을 수 없습니다.');
      if (item.deletedAt != null) return;
      if (item.revision !== expectedRevision)
        throw fail(409, '알고리즘이 수정되었습니다. 최신 버전을 확인한 뒤 다시 삭제하세요.');
      item.deletedAt = new Date().toISOString();
    });
  }
  updateUser(id, input) {
    return this.change((data) => {
      const user = data.users.find((u) => u.id === id);
      if (!user) throw fail(404, '사용자를 찾을 수 없습니다.');
      if (typeof input.active !== 'boolean' || !['user', 'admin'].includes(input.role))
        throw fail(400, '잘못된 사용자 설정입니다.');
      if (input.expectedActive !== undefined || input.expectedRole !== undefined) {
        if (
          typeof input.expectedActive !== 'boolean' ||
          !['user', 'admin'].includes(input.expectedRole)
        )
          throw fail(400, '사용자 설정의 이전 상태를 확인하세요.');
        if (user.active !== input.expectedActive || user.role !== input.expectedRole)
          throw fail(409, '다른 관리자가 계정 설정을 변경했습니다. 최신 목록을 확인하세요.');
      }
      if (
        user.active &&
        user.role === 'admin' &&
        (!input.active || input.role !== 'admin') &&
        data.users.filter((u) => u.active && u.role === 'admin').length === 1
      )
        throw fail(409, '마지막 활성 관리자는 해제할 수 없습니다.');
      Object.assign(user, { active: input.active, role: input.role });
      return user;
    });
  }
}
