function cleanDescription(value) {
  return (typeof value === 'string' ? value : '')
    .replace(/<\/(?:li|p|div|h[1-6])>|<br\s*\/?>/gi, '\n')
    .replace(/<[^>]*>/g, '')
    .replace(/&(#x[0-9a-f]+|#\d+|amp|lt|gt|quot|apos|nbsp);/gi, (entity, value) => {
      const named = { amp: '&', lt: '<', gt: '>', quot: '"', apos: "'", nbsp: ' ' };
      value = value.toLowerCase();
      if (value in named) return named[value];
      const point = value.startsWith('#x') ? parseInt(value.slice(2), 16) : Number(value.slice(1));
      return point > 0 && point <= 0x10ffff ? String.fromCodePoint(point) : entity;
    }).trim().slice(0, 14000);
}

function formatSalary(salary) {
  if (!salary || (salary.from == null && salary.to == null)) return '';
  const fmt = new Intl.NumberFormat('ru-RU');
  const currency = { RUR: '₽', RUB: '₽', KGS: 'сом', KZT: '₸', USD: '$', EUR: '€' }[salary.currency] ?? salary.currency;
  let pay;
  if (salary.from === salary.to) pay = fmt.format(salary.from);
  else if (salary.from == null) pay = 'до ' + fmt.format(salary.to);
  else if (salary.to == null) pay = 'от ' + fmt.format(salary.from);
  else pay = fmt.format(salary.from) + '–' + fmt.format(salary.to);
  return [pay, currency, salary.mode?.name, salary.gross === true ? 'до налогов' : salary.gross === false ? 'на руки' : ''].filter(Boolean).join(' ');
}

function readPosting(html) {
  for (const script of html.matchAll(/<script\b[^>]*\btype=["']application\/ld\+json["'][^>]*>([\s\S]*?)<\/script>/gi)) {
    let json;
    try { json = JSON.parse(script[1]); } catch { continue; }
    const items = Array.isArray(json) ? json : Array.isArray(json?.['@graph']) ? json['@graph'] : [json];
    const posting = items.find(item => item?.['@type'] === 'JobPosting');
    const description = cleanDescription(posting?.description);
    if (!posting?.title || !description) continue;
    const base = posting.baseSalary;
    const value = base?.value;
    const exact = typeof value === 'number' ? value : value?.value;
    const pay = formatSalary({
      from: value?.minValue ?? exact,
      to: value?.maxValue ?? exact,
      currency: base?.currency,
      mode: { name: { MONTH: 'в месяц', HOUR: 'в час', YEAR: 'в год', DAY: 'в день', WEEK: 'в неделю' }[value?.unitText] }
    });
    return { title: posting.title, company: posting.hiringOrganization?.name ?? '', description, pay };
  }
  return null;
}

export async function readVacancy(link, fetcher, hhContact) {
  let apiProblem = '';
  if (hhContact.includes('@')) {
    const endpoint = new URL('https://api.hh.ru/vacancies/' + link.id);
    endpoint.searchParams.set('host', link.host);
    try {
      const response = await fetcher(endpoint.href, {
        headers: { 'HH-User-Agent': 'PersonalCoverLetter/1.0 (' + hhContact + ')' },
        redirect: 'error', signal: AbortSignal.timeout(10000)
      });
      if (response.ok) {
        const data = await response.json();
        const description = cleanDescription(data.description);
        if (data.name && description) {
          return {
            title: data.name, company: data.employer?.name ?? '', description,
            pay: formatSalary(data.salary_range) || formatSalary(data.salary)
          };
        }
        apiProblem = 'API не вернуло название или описание. ';
      } else {
        apiProblem = 'API HeadHunter: HTTP ' + response.status + '. ';
      }
    } catch {
      apiProblem = 'API HeadHunter недоступно. ';
    }
  }
  let page;
  try {
    page = await fetcher(link.url, {
      headers: { 'User-Agent': 'PersonalCoverLetter/1.0', Accept: 'text/html' },
      redirect: 'manual', signal: AbortSignal.timeout(10000)
    });
  } catch {
    throw new Error(apiProblem + 'Публичная страница вакансии недоступна.');
  }
  if (!page.ok) throw new Error(apiProblem + 'Страница вакансии: HTTP ' + page.status + '.');
  const vacancy = readPosting(await page.text());
  if (!vacancy) throw new Error(apiProblem + 'На публичной странице нет структурированных данных вакансии.');
  return vacancy;
}
export function parseVacancyLink(url) {
  const match = typeof url === 'string' &&
    /^https:\/\/((?:[a-z0-9-]+\.)*(hh\.ru|headhunter\.kg))\/vacancy\/(\d{1,16})\/?(?:[?#].*)?$/i.exec(url);
  if (!match) throw new Error('Укажите ссылки на отдельные вакансии HeadHunter.');
  const [, domain, host, id] = match;
  return { host: host.toLowerCase(), id, url: 'https://' + domain.toLowerCase() + '/vacancy/' + id };
}

export function makeBatchQueue(read, generate, serialize) {
  let batches = [];
  function add(links, resumeLink) {
    const unique = new Map(links.map(link => [link.host + '/' + link.id, link]));
    const batch = {
      id: globalThis.crypto.randomUUID(),
      items: [...unique.values()].map(link => ({ url: link.url, title: '', pay: '', state: 'queued' }))
    };
    if (batches.filter(item => item.items.some(job => ['queued', 'running'].includes(job.state))).length >= 8) {
      throw new Error('Очередь заполнена.');
    }
    batches = [batch, ...batches].slice(0, 8);

    serialize(async () => {
      let index = 0;
      for (const link of unique.values()) {
        const job = batch.items[index++];
        job.state = 'running';
        try {
          const vacancy = await read(link);
          Object.assign(job, { title: vacancy.title, pay: vacancy.pay });
          job.letter = await generate(vacancy, resumeLink);
          job.state = 'ready';
        } catch (error) {
          Object.assign(job, { state: 'failed', error: error.message });
        }
      }
    });
    return batch;
  }
  return { add, latest: () => batches[0] ?? null, get: id => batches.find(batch => batch.id === id) };
}


