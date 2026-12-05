const extension = globalThis.browser ?? globalThis.chrome;
const form = document.querySelector('form');
const resume = document.querySelector('#resume');
const token = document.querySelector('#token');
const refresh = document.querySelector('#refresh');
const status = document.querySelector('#status');
const result = document.querySelector('#result');
const letter = document.querySelector('#letter');
const copy = document.querySelector('#copy');
const generateButton = form.querySelector('button[type="submit"]');
const draftTitle = document.querySelector('#draft-title');
let submitting = true;
let currentJob;

function updateControls() {
  for (const field of form.elements) field.disabled = submitting;
  generateButton.disabled ||= currentJob?.state === 'pending';
}

function renderJob(job) {
  const previous = currentJob;
  currentJob = job;
  updateControls();
  result.hidden = job?.state !== 'ready';
  if (job?.state === 'pending') status.textContent = 'Составляю письмо для вакансии «' + job.title + '»…';
  if (job?.state === 'failed') status.textContent = job.error;
  if (job?.state === 'ready' && (previous?.id !== job.id || previous?.state !== job.state)) {
    status.textContent = '';
    draftTitle.textContent = 'Черновик для вакансии «' + job.title + '»';
    letter.value = job.letter;
  }
}

extension.storage.onChanged.addListener((changes, area) => {
  if (area === 'local' && changes.letterJob) renderJob(changes.letterJob.newValue);
});

function extractVacancy() {
  if (!/^https:\/\/(?:[a-z0-9-]+\.)*(?:hh\.ru|headhunter\.kg)\/vacancy\/\d+(?=[/?#]|$)/i.test(location.href)) return null;
  return {
    title: document.querySelector('[data-qa="vacancy-title"], h1')?.innerText.trim(),
    company: document.querySelector('[data-qa="vacancy-company-name"]')?.innerText.trim(),
    description: document.querySelector('[data-qa="vacancy-description"]')?.innerText.trim().slice(0, 14000)
  };
}

async function activeVacancyTab() {
  const [tab] = await extension.tabs.query({ active: true, currentWindow: true });
  if (!/^https:\/\/(?:[a-z0-9-]+\.)*(?:hh\.ru|headhunter\.kg)\/vacancy\/\d+(?=[/?#]|$)/i.test(tab?.url ?? '')) {
    throw new Error('Откройте отдельную страницу вакансии на hh.ru или headhunter.kg.');
  }
  return tab;
}

async function activeVacancy() {
  const tab = await activeVacancyTab();
  const [extraction] = await extension.scripting.executeScript({
    target: { tabId: tab.id }, func: extractVacancy
  });
  if (!extraction?.result?.title || !extraction.result.description) {
    throw new Error('Описание вакансии не найдено. Дождитесь загрузки страницы и повторите.');
  }
  return extraction.result;
}

form.addEventListener('submit', async (event) => {
  event.preventDefault();
  const update = event.submitter === refresh;
  const resumeUrl = resume.value.trim();
  const localToken = token.value.trim();
  submitting = true; updateControls();
  status.textContent = update ? 'Загружаю резюме…' : 'Составляю письмо…';

  try {
    await extension.storage.local.set({ resumeUrl, localToken });
    if (!update) {
      const vacancy = await activeVacancy();
      const response = await extension.runtime.sendMessage({ type: 'generateLetter', resumeUrl, localToken, vacancy });
      if (response.error) throw new Error(response.error);
      return;
    }
    const body = { resumeUrl };
    let response;
    try {
      response = await fetch('http://127.0.0.1:8932/resume', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + localToken },
        body: JSON.stringify(body),
        signal: AbortSignal.timeout(110000)
      });
    } catch {
      throw new Error('Локальный сервер недоступен или истекло время ожидания.');
    }
    const data = await response.json();
    if (!response.ok) throw new Error(data.error);
    const source = data.source === 'snapshot' ? 'Загружен локальный снимок из PDF.' : 'Резюме обновлено через HeadHunter.';
    status.textContent = source + ' Кэш до ' + new Date(data.expiresAt).toLocaleString('ru-RU') + '.';
  } catch (error) {
    status.textContent = error.message;
  } finally {
    submitting = false; updateControls();
  }
});

document.querySelector('#add-desktop').addEventListener('click', async () => {
  const localToken = token.value.trim();
  if (!localToken) {
    status.textContent = 'Введите ключ из настроек desktop-приложения.';
    token.focus();
    return;
  }
  submitting = true;
  updateControls();
  try {
    const tab = await activeVacancyTab();
    let response;
    try {
      response = await fetch('http://127.0.0.1:8932/vacancy-inbox', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + localToken },
        body: JSON.stringify({ url: tab.url }),
        signal: AbortSignal.timeout(8000)
      });
    } catch {
      throw new Error('Запустите локальный сервер в desktop-приложении.');
    }
    if (response.status === 404) throw new Error('Обновите desktop-приложение и запустите сервер из него.');
    const data = await response.json();
    if (!response.ok) throw new Error(data.error);
    status.textContent = data.added
      ? 'Вакансия отправлена во вкладку «Пакетная генерация».'
      : 'Вакансия уже отправлена в desktop-приложение.';
  } catch (error) {
    status.textContent = error.message;
  } finally {
    submitting = false;
    updateControls();
  }
});

copy.addEventListener('click', async () => {
  try {
    await navigator.clipboard.writeText(letter.value);
    status.textContent = 'Письмо скопировано.';
  } catch {
    letter.select();
    status.textContent = 'Скопируйте выделенный текст вручную.';
  }
});

function saveSetting(input, key) {
  input.addEventListener('input', () => {
    extension.storage.local.set({ [key]: input.value.trim() }).catch(() => {
      status.textContent = 'Не удалось сохранить настройки расширения.';
    });
  });
}

saveSetting(resume, 'resumeUrl');
saveSetting(token, 'localToken');

submitting = true; updateControls();
extension.storage.local.get(['resumeUrl', 'localToken', 'letterJob']).then(settings => {
  resume.value = settings.resumeUrl ?? '';
  token.value = settings.localToken ?? '';
  if (!currentJob) renderJob(settings.letterJob);
}).catch(() => {
  status.textContent = 'Не удалось прочитать настройки расширения.';
}).finally(() => {
  submitting = false; updateControls();
});




