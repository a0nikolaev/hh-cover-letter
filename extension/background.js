const extension = globalThis.browser ?? globalThis.chrome;
const pollAlarm = 'cover-letter-progress';
let busy = false;
let timer;

async function request(path, token, body) {
  const response = await fetch('http://127.0.0.1:8932/' + path, {
    method: body ? 'POST' : 'GET',
    headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + token },
    body: body ? JSON.stringify(body) : undefined,
    signal: AbortSignal.timeout(8000)
  });
  const data = await response.json();
  if (!response.ok) throw new Error(data.error);
  return data;
}

function schedulePoll() {
  clearTimeout(timer);
  timer = setTimeout(poll, 2000);
}

async function finish(job, outcome) {
  await extension.storage.local.set({
    letterJob: { id: job.id, title: job.title, ...outcome }
  });
  clearTimeout(timer);
  await extension.alarms.clear(pollAlarm);
  await extension.notifications.create(job.id, {
    type: 'basic',
    iconUrl: extension.runtime.getURL('icon-48.png'),
    title: outcome.state === 'ready' ? 'Сопроводительное письмо готово' : 'Не удалось составить письмо',
    message: job.title
  }).catch(() => {});
}

async function poll() {
  if (busy) return;
  busy = true;
  try {
    const { letterJob: job } = await extension.storage.local.get('letterJob');
    if (job?.state !== 'pending') {
      await extension.alarms.clear(pollAlarm);
      return;
    }
    try {
      // Repeating the start request with the same ID is safe if its first response was lost.
      const outcome = job.input
        ? await request('jobs', job.token, { ...job.input, jobId: job.id })
        : await request('jobs/' + job.id, job.token);
      if (outcome.state === 'pending') {
        if (job.input) {
          delete job.input;
          await extension.storage.local.set({ letterJob: job });
        }
        schedulePoll();
      } else {
        await finish(job, outcome);
      }
    } catch (error) {
      await finish(job, { state: 'failed', error: error instanceof TypeError ? 'Локальный сервер недоступен.' : error.message });
    }
  } finally {
    busy = false;
  }
}

async function start({ resumeUrl, vacancy, localToken }) {
  if (busy) return { error: 'Письмо уже составляется.' };
  busy = true;
  try {
    const { letterJob } = await extension.storage.local.get('letterJob');
    if (letterJob?.state === 'pending') return { error: 'Письмо уже составляется.' };
    await extension.storage.local.set({
      letterJob: {
        id: crypto.randomUUID(), title: vacancy.title, state: 'pending',
        token: localToken, input: { resumeUrl, vacancy }
      }
    });
    await extension.alarms.create(pollAlarm, { delayInMinutes: 0.5, periodInMinutes: 0.5 });
  } finally {
    busy = false;
  }
  await poll();
  return {};
}

extension.runtime.onMessage.addListener((message, sender, reply) => {
  if (message?.type !== 'generateLetter') return false;
  start(message).then(reply, error => reply({ error: error.message }));
  return true;
});

extension.alarms.onAlarm.addListener(alarm => {
  if (alarm.name === pollAlarm) return poll();
});
