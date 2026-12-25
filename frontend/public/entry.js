import { api, accountBar } from './account.js';
const $ = (id) => document.getElementById(id);
const status = (message) => {
  $('entry-status').textContent = message;
};
const requested = new URLSearchParams(location.search).get('next');
// Only application destinations are accepted, never URLs supplied by a caller.
const eventPath =
  /^\/(?:events\/[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}(?:\/games\/[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12})?|admin\/tournaments\/[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}(?:\/maps\/editor)?)$/i;
const next =
  [
    '/',
    '/editor',
    '/game',
    '/admin',
    '/admin/maps',
    '/admin/maps/editor',
    '/events',
    '/admin/tournaments',
  ].includes(requested) || eventPath.test(requested || '')
    ? requested
    : '/';
try {
  const page = document.body.dataset.page;
  if (page === 'home') {
    const session = await accountBar();
    if (!session.user) location.replace('/signin');
    else $('admin-entry').hidden = session.user.role !== 'admin';
  } else {
    const signup = location.pathname === '/signup';
    for (const name of ['signin', 'signup'])
      $(name + '-tab').href = `/${name}?next=${encodeURIComponent(next)}`;
    $(signup ? 'signup-tab' : 'signin-tab').setAttribute('aria-current', 'page');
    document.title = `${signup ? '가입' : '로그인'} · Coin Hunter`;
    const destinations = {
      '/': '홈 화면',
      '/editor': '알고리즘 작업실',
      '/game': '게임 플레이',
      '/admin': '관리자 페이지',
      '/admin/maps/editor': '게임맵 제작',
      '/admin/maps': '맵 관리',
      '/events': '이벤트 목록',
      '/admin/tournaments': '대회 관리',
    };
    $('destination').textContent = next.startsWith('/admin')
      ? `관리자 계정으로 로그인하면 ${destinations[next] || '대회 관리'}로 이동합니다.`
      : `로그인 후 ${destinations[next] || '대회 페이지'}로 이동합니다.`;
    if (signup)
      $('auth-description').textContent =
        '별도 비밀번호 없이 회사 계정으로 가입합니다. 기존 계정이면 바로 로그인됩니다.';
    const session = await api('/api/session');
    if (session.user) {
      location.replace(
        next.startsWith('/admin') && session.user.role !== 'admin' ? '/errors/403' : next,
      );
    } else {
      $('guest-link').hidden = false;
      $('guest-help').hidden = false;
      if (session.mock) {
        $('mock-identity').hidden = false;
        for (const email of session.identities) $('identity').add(new Option(email, email));
        $('authenticate').disabled = false;
        $('authenticate').textContent = signup
          ? '목업 계정으로 가입하고 계속'
          : '목업 로그인하고 계속';
      } else {
        $('identity').disabled = true;
        $('authenticate').disabled = !session.google;
        $('authenticate').textContent = session.google
          ? 'Google 계정으로 계속'
          : 'Google 로그인 준비 중';
        if (!session.google) status('Google 인증 연결 설정이 필요합니다.');
      }
      const authError = new URLSearchParams(location.search).get('authError');
      if (authError) {
        status(
          authError === 'denied'
            ? '허용된 계정인지 또는 계정 이용 상태를 확인하세요.'
            : '로그인이 취소되었거나 인증에 실패했습니다. 다시 시도하세요.',
        );
        history.replaceState(null, '', `${location.pathname}?next=${encodeURIComponent(next)}`);
      }
      $('auth-form').addEventListener('submit', async (event) => {
        event.preventDefault();
        if ($('authenticate').disabled) return;
        if (session.google) {
          $('authenticate').disabled = true;
          location.assign(`/api/auth/google/start?next=${encodeURIComponent(next)}`);
          return;
        }
        $('authenticate').disabled = true;
        status('로그인하고 있습니다…');
        try {
          const login = await api('/api/auth/mock', {
            method: 'POST',
            body: JSON.stringify({ email: $('identity').value }),
          });
          location.replace(
            next.startsWith('/admin') && login.user.role !== 'admin' ? '/errors/403' : next,
          );
        } catch (error) {
          status(error.message);
          $('authenticate').disabled = false;
        }
      });
    }
  }
} catch (error) {
  status(error.message);
}
