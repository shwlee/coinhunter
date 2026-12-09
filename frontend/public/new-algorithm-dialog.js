import { writeAlgorithm } from './account.js';
import {
  ALGORITHM_LANGUAGES,
  emptyAlgorithmFor,
  unavailableLanguage,
} from './algorithm-languages.js';

export function readAlgorithmName(value) {
  const name = value.trim();
  if (!name || name.length > 80) throw new Error('알고리즘 이름을 1~80자로 입력하세요.');
  return name;
}

export async function createAlgorithm({ name, language }) {
  const source = emptyAlgorithmFor(language);
  const item = await writeAlgorithm({ name, language, source });
  return { ...item, source };
}

export function createNewAlgorithmDialog(dialog, onCreate) {
  dialog.innerHTML = `
    <form id="new-form">
      <h2 id="new-title">새 알고리즘 만들기</h2>
      <div class="new-fields">
        <label for="new-language">언어</label>
        <select id="new-language" required></select>
        <label for="new-name">알고리즘 이름</label>
        <input id="new-name" type="text" maxlength="80" required />
      </div>
      <p id="new-error" class="document-error" role="alert" hidden></p>
      <div class="dialog-actions">
        <button id="cancel-new" class="button" type="button">취소</button>
        <button id="confirm-new" class="button primary" type="submit">만들기</button>
      </div>
    </form>`;
  const select = dialog.querySelector('#new-language');
  const name = dialog.querySelector('#new-name');
  const submit = dialog.querySelector('#confirm-new');
  const cancel = dialog.querySelector('#cancel-new');
  const errorMessage = dialog.querySelector('#new-error');
  let capabilities;
  let opening = 0;
  cancel.onclick = () => dialog.close();
  dialog.oncancel = (event) => {
    if (cancel.disabled) event.preventDefault();
  };
  dialog.querySelector('#new-form').onsubmit = async (event) => {
    event.preventDefault();
    if (submit.disabled) return;
    name.disabled = select.disabled = submit.disabled = cancel.disabled = true;
    submit.textContent = '코드 검사 중…';
    errorMessage.hidden = true;
    try {
      const documentName = readAlgorithmName(name.value);
      const language = select.value;
      const reason = unavailableLanguage(capabilities, language, true);
      if (reason) throw new Error(reason);
      if (await onCreate({ name: documentName, language })) dialog.close();
    } catch (error) {
      errorMessage.textContent = error.message;
      errorMessage.hidden = false;
    } finally {
      name.disabled = select.disabled = submit.disabled = cancel.disabled = false;
      submit.textContent = '만들기';
    }
  };

  return async function open(availableLanguages, preferredLanguage) {
    if (dialog.open) return;
    const request = ++opening;
    select.replaceChildren();
    select.disabled = submit.disabled = true;
    name.value = '';
    errorMessage.hidden = true;
    dialog.showModal();
    name.focus();
    const available = await availableLanguages;
    if (!dialog.open || request !== opening) return;
    capabilities = available;
    for (const language of ALGORITHM_LANGUAGES) {
      const reason = unavailableLanguage(capabilities, language.id, true);
      const option = new Option(`${language.name}${reason ? ' · 사용 불가' : ''}`, language.id);
      option.disabled = Boolean(reason);
      option.title = reason;
      select.add(option);
    }
    const enabled = [...select.options].filter((option) => !option.disabled);
    select.value =
      enabled.find((option) => option.value === preferredLanguage)?.value ??
      enabled[0]?.value ??
      '';
    select.disabled = submit.disabled = !select.value;
    errorMessage.hidden = Boolean(select.value);
    errorMessage.textContent = '현재 사용할 수 있는 언어가 없습니다.';
  };
}
