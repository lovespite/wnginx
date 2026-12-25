"use strict";

const byId = id => document.getElementById(id);
const cards = byId("cards"), search = byId("search");
const tagOptions = byId("tag-options"), moreTags = byId("more-tags");
const popup = byId("popup");
const selectedTags = new Set();
const expandedCards = new Set();
const tagLimit = 8;
const favoriteKey = "wnginx.favorites.v1";
let ranked = [], apps = [], ready = false, loading = false, noticeTimeout, lastNotice, lastNews;
let checkPopup = true, popupKey;
let favorites = loadFavorites();
byId("address").textContent = location.host;

function toast(text) {
  clearTimeout(noticeTimeout);
  byId("notice").textContent = text;
  noticeTimeout = setTimeout(() => byId("notice").textContent = "", 1900);
}
function loadFavorites() {
  try {
    const saved = JSON.parse(localStorage.getItem(favoriteKey));
    if (Array.isArray(saved)) return new Set(saved.filter(key => typeof key === "string"));
  } catch {}
  return new Set();
}

function toggleFavorite(key) {
  const adding = !favorites.has(key);
  if (adding) favorites.add(key);
  else favorites.delete(key);
  try {
    localStorage.setItem(favoriteKey, JSON.stringify([...favorites]));
    toast(adding ? "已收藏并置顶" : "已取消收藏");
  } catch {
    toast("浏览器存储不可用，收藏仅在当前页面生效");
  }
  renderCards();
}

function trackClick(item) {
  // Keep navigation native (including Ctrl+click and middle click). The beacon
  // must never delay navigation or turn an analytics outage into a dead link.
  fetch(item.clickUrl, {method:"POST", headers:{"X-Wnginx-Click":"1"}, keepalive:true}).catch(() => {});
}

function tagButton(label, key, count) {
  const button = document.createElement("button");
  button.type = "button";
  button.dataset.tag = key;
  button.title = "筛选：" + label + "（可多选，匹配任一标签）";
  const name = document.createElement("span");
  name.textContent = label;
  button.append(name);
  if (count !== undefined) {
    const total = document.createElement("small");
    total.textContent = count;
    button.append(total);
  }
  button.onclick = () => {
    if (selectedTags.has(key)) selectedTags.delete(key);
    else selectedTags.add(key);
    applyTags();
  };
  return button;
}

function renderTagOptions() {
  const groups = new Map();
  let untagged = 0;
  for (const app of ranked) {
    if (!app.tags.length) untagged++;
    for (const tag of app.tags) {
      const key = tag.toLowerCase();
      if (!groups.has(key)) groups.set(key, {label:tag, count:0});
      groups.get(key).count++;
    }
  }
  byId("tag-filters").hidden = !groups.size;
  const sorted = [...groups].sort(([,a], [,b]) =>
    b.count - a.count || a.label.localeCompare(b.label, "zh-CN"));
  // Empty names are discarded on save, so this key can only mean "untagged".
  if (groups.size && untagged) sorted.push(["", {label:"未设置标签", count:untagged}]);
  const focused = tagOptions.contains(document.activeElement) ? document.activeElement.dataset.tag : undefined;
  tagOptions.replaceChildren(...sorted.map(([key, group]) => tagButton(group.label, key, group.count)));
  for (const key of selectedTags) {
    if (!groups.size || (key ? !groups.has(key) : !untagged)) selectedTags.delete(key);
  }
  if (focused !== undefined) {
    const button = [...tagOptions.children].find(el => el.dataset.tag === focused);
    button?.focus({preventScroll:true});
  }
}

function applyTags() {
  byId("all-tags").setAttribute("aria-pressed", String(!selectedTags.size));
  for (const button of document.querySelectorAll("button[data-tag]"))
    button.setAttribute("aria-pressed", String(selectedTags.has(button.dataset.tag)));
  const expanded = moreTags.getAttribute("aria-expanded") === "true";
  const extra = [...tagOptions.children].slice(tagLimit);
  for (const button of extra) button.hidden = !expanded && !selectedTags.has(button.dataset.tag);
  moreTags.hidden = !extra.length || (!expanded && extra.every(button => !button.hidden));
  moreTags.textContent = expanded ? "收起" : "更多标签";
  filter();
}

function addCardTags(row, {tags, clickUrl}) {
  for (const tag of tags) row.append(tagButton(tag, tag.toLowerCase()));
  if (tags.length <= 3) return;
  const toggle = document.createElement("button");
  toggle.type = "button";
  toggle.className = "more";
  function setExpanded(open) {
    toggle.setAttribute("aria-expanded", String(open));
    toggle.title = open ? "收起标签" : "显示全部标签";
    toggle.textContent = open ? "收起" : "+" + (tags.length - 3);
  }
  setExpanded(expandedCards.has(clickUrl));
  toggle.onclick = () => {
    if (!expandedCards.delete(clickUrl)) expandedCards.add(clickUrl);
    setExpanded(expandedCards.has(clickUrl));
    showCardTags(row, search.value.trim().toLowerCase());
  };
  row.append(toggle);
}

function showCardTags(row, query) {
  const tags = [...row.querySelectorAll("[data-tag]")];
  const expanded = row.querySelector(".more").getAttribute("aria-expanded") === "true";
  // Make the reason for a search hit visible even if it was the last tag.
  const matches = tags.filter(button => query && button.dataset.tag.includes(query));
  const chosen = tags.filter(button => selectedTags.has(button.dataset.tag));
  const priority = [...new Set([...matches, ...chosen, ...tags])].slice(0, 3);
  for (const tag of tags) tag.hidden = !expanded && !priority.includes(tag);
}

function buildCard(item) {
  const card = byId("card").content.firstElementChild.cloneNode(true);
  const link = card.querySelector(".entry");
  link.href = item.href;
  link.onclick = () => trackClick(item);
  link.onauxclick = event => { if (event.button === 1) trackClick(item); };
  const favorite = card.querySelector(".favorite");
  const pinned = favorites.has(item.clickUrl);
  favorite.setAttribute("aria-pressed", String(pinned));
  favorite.title = pinned ? "取消收藏" : "收藏并置顶";
  favorite.setAttribute("aria-label", favorite.title + " " + item.title);
  favorite.onclick = () => toggleFavorite(item.clickUrl);
  for (const [name, label] of [["clicks","卡片点击"], ["visits","页面访问"]]) {
    const counter = card.querySelector("." + name);
    const value = item[name].toLocaleString("zh-CN");
    counter.querySelector("span").textContent = item[name] >= 10000 ?
      (item[name] / 10000).toFixed(1) + "万" : value;
    counter.title = label + " " + value + " 次" + (name === "visits" ? "，近 7 天 " + item.heat + " 次" : "");
    counter.setAttribute("aria-label", counter.title);
  }
  link.title = [item.title, item.description, item.href].filter(Boolean).join("\n");
  link.setAttribute("aria-label", item.title);
  card.querySelector("h2").textContent = item.title;
  card.querySelector("p").textContent = item.description;
  addCardTags(card.querySelector(".card-tags"), item);
  card.querySelector("code").textContent = item.href;
  card.querySelector(".direct").hidden = item.mode !== "redirect";
  const banner = card.querySelector(".banner img");
  if (item.illustration.startsWith("/_wnginx/image/")) {
    banner.addEventListener("error", () => { banner.src = "/_wnginx/art/" + item.symbol + ".svg"; }, {once: true});
  }
  banner.src = item.illustration;
  const avatar = card.querySelector(".avatar");
  if (item.icon.startsWith("/_wnginx/image/")) {
    const image = new Image();
    image.loading = "lazy";
    image.alt = "";
    image.addEventListener("error", () => { image.src = "/_wnginx/mark.svg"; }, {once: true});
    image.src = item.icon;
    avatar.append(image);
  } else if (item.icon) {
    avatar.textContent = item.icon;
    if ([...item.icon].length > 2 && !/\p{Extended_Pictographic}/u.test(item.icon)) avatar.classList.add("long");
  } else {
    avatar.classList.add(item.symbol);
    const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    svg.setAttribute("class", "icon");
    const use = document.createElementNS(svg.namespaceURI, "use");
    use.setAttribute("href", "#" + item.symbol);
    svg.append(use);
    avatar.append(svg);
  }
  return card;
}

function renderCards() {
  const active = document.activeElement;
  const previous = active.closest?.(".card");
  const focused = previous?.querySelector(".entry").getAttribute("href");
  const order = item => Number(favorites.has(item.clickUrl));
  // Modern JS sort is stable. Each group keeps the server's heat ranking.
  apps = [...ranked].sort((a, b) => order(b) - order(a));
  cards.replaceChildren(...apps.map(buildCard));
  applyTags();
  const index = apps.findIndex(app => app.href === focused);
  if (index >= 0) {
    const card = cards.children[index];
    if (active.matches(".more") && card.querySelector(".more")) {
      card.querySelector(".more").focus({preventScroll:true});
      return;
    }
    const tag = [...card.querySelectorAll("[data-tag]")].find(button => button.dataset.tag === active.dataset.tag);
    (tag || card.querySelector(active.matches(".favorite") ? ".favorite" : ".entry")).focus({preventScroll:true});
  }
}

function filter() {
  const query = search.value.trim().toLowerCase();
  const filtering = query || selectedTags.size;
  let found = 0;
  apps.forEach((app, index) => {
    const matchesTag = !selectedTags.size || (app.tags.length
      ? app.tags.some(tag => selectedTags.has(tag.toLowerCase())) : selectedTags.has(""));
    const visible = matchesTag && (!query || [app.title, app.description, app.href, ...app.tags]
      .some(s => s.toLowerCase().includes(query)));
    cards.children[index].hidden = !visible;
    if (visible && app.tags.length > 3) showCardTags(cards.children[index].querySelector(".card-tags"), query);
    if (visible) found++;
  });
  byId("empty").hidden = found > 0;
  byId("count").hidden = !ready;
  byId("count").textContent = filtering ? found + " / " + apps.length : apps.length + " 个可用";
  byId("count").classList.toggle("off", found === 0);
  if (!found && ready) {
    byId("empty-title").textContent = filtering ? "没有找到匹配的应用" : "暂无可用应用";
    byId("hint").textContent = filtering ? "试试其他关键词，或清除筛选条件。" : "应用启动后会自动显示在这里。";
    byId("clear").hidden = !filtering;
  }
}

function measureNotice() {
  if (byId("announcement").hidden) return;
  const body = byId("announcement-body"), expand = byId("expand");
  body.classList.add("short");
  expand.hidden = body.scrollHeight <= body.clientHeight + 1;
  body.classList.toggle("short", !expand.hidden && expand.getAttribute("aria-expanded") === "false");
}
byId("expand").onclick = () => {
  const button = byId("expand");
  const next = button.getAttribute("aria-expanded") !== "true";
  button.setAttribute("aria-expanded", String(next));
  button.textContent = next ? "收起" : "展开";
  byId("announcement-body").classList.toggle("short", !next);
};
window.addEventListener("resize", measureNotice);

// NoticeFile already produces allowlisted HTML. Rebuild the DOM here too,
// so pasted styles, arbitrary attributes and active elements cannot run.
function renderNoticeBody(body, html) {
  const template = document.createElement("template");
  template.innerHTML = html;
  const allowed = new Set("p div br b strong i em u s strike ul ol li h3 blockquote a".split(" "));
  function append(parent, node) {
    if (node.nodeType === Node.TEXT_NODE) { parent.append(node.data); return; }
    if (!allowed.has(node.localName)) return;
    const clean = document.createElement(node.localName);
    if (node.localName === "a") {
      if (!/^https?:\/\//i.test(node.getAttribute("href") || "")) return;
      clean.href = node.getAttribute("href");
      clean.target = "_blank";
      clean.rel = "noopener noreferrer";
    }
    for (const child of node.childNodes) append(clean, child);
    parent.append(clean);
  }
  body.replaceChildren();
  for (const child of template.content.childNodes) append(body, child);
}

function showNotice(data) {
  const snapshot = JSON.stringify(data);
  if (lastNotice === snapshot) return;
  byId("announcement").hidden = !data.enabled;
  byId("announcement-title").textContent = data.title;
  renderNoticeBody(byId("announcement-body"), data.html);
  if (data.enabled) {
    byId("expand").setAttribute("aria-expanded", "false");
    byId("expand").textContent = "展开";
    measureNotice();
  }
  lastNotice = snapshot;
}

function showPopup(data) {
  // Only check on page entry. A failed request can retry at the next refresh.
  checkPopup = false;
  if (!data.enabled || !data.publicationId) return popup.close();
  popupKey = "wnginx.popup." + data.publicationId;
  try {
    if (localStorage.getItem(popupKey)) return popup.close();
  } catch {}
  byId("popup-title").textContent = data.title;
  renderNoticeBody(byId("popup-body"), data.html);
  popup.showModal();
}
byId("acknowledge").onclick = () => {
  popup.close();
  try {
    localStorage.setItem(popupKey, "1");
  } catch {
    toast("浏览器存储不可用，下次打开时将再次显示通知");
  }
};

function showNews(items) {
  const snapshot = JSON.stringify(items);
  if (lastNews === snapshot) return;
  const links = items.slice(0, 12).map(item => {
    const link = document.createElement("a");
    link.href = item.href;
    link.textContent = link.title = item.title;
    return link;
  });
  if (!links.length) {
    const empty = document.createElement("p");
    empty.textContent = "暂无新闻";
    links.push(empty);
  }
  byId("news-links").replaceChildren(...links);
  lastNews = snapshot;
}

async function readJson(name) {
  const response = await fetch("/_wnginx/" + name + ".json", {cache:"no-store", signal:AbortSignal.timeout(8000)});
  if (!response.ok) throw new Error();
  return response.json();
}
async function refresh(manual = false) {
  if (loading) return;
  loading = true;
  if (manual) {
    byId("refresh").classList.add("rotating");
    setTimeout(() => byId("refresh").classList.remove("rotating"), 550);
  }
  const extras = [
    readJson("notice").then(showNotice),
    readJson("news").then(showNews)
  ];
  if (checkPopup) extras.push(readJson("popup").then(showPopup));
  const pending = Promise.allSettled(extras);
  try {
    const data = await readJson("apps");
    byId("error").hidden = true;
    if (!ready || JSON.stringify(data) !== JSON.stringify(ranked)) {
      ready = true;
      ranked = data;
      renderTagOptions();
      renderCards();
    }
    if (manual) toast("应用列表已刷新");
  } catch {
    byId("error").hidden = false;
    byId("error").textContent = ready ? "未能更新，当前显示上次读取的应用。" : "无法获取应用列表，请刷新重试。";
    if (!ready) byId("empty").hidden = true;
  } finally {
    await pending;
    loading = false;
  }
}

function setLayout(list) {
  cards.classList.toggle("list", list);
  byId("grid-view").setAttribute("aria-pressed", String(!list));
  byId("list-view").setAttribute("aria-pressed", String(list));
  try { localStorage.setItem("wnginx.layout", list ? "list" : "grid"); } catch {}
}

byId("grid-view").onclick = () => setLayout(false);
byId("list-view").onclick = () => setLayout(true);
byId("refresh").onclick = () => refresh(true);
byId("all-tags").onclick = () => { selectedTags.clear(); applyTags(); };
moreTags.onclick = () => {
  moreTags.setAttribute("aria-expanded", String(moreTags.getAttribute("aria-expanded") !== "true"));
  applyTags();
};
byId("clear").onclick = () => { search.value = ""; selectedTags.clear(); applyTags(); search.focus(); };
search.oninput = filter;
document.addEventListener("keydown", event => {
  if (popup.open) return;
  if (event.key === "/" && event.target !== search && !(event.ctrlKey || event.altKey || event.metaKey)) {
    event.preventDefault();
    search.focus();
  }
  if (event.key === "Enter" && !event.isComposing && event.target === search)
    cards.querySelector(".card:not([hidden]) .entry")?.click();
});
window.addEventListener("storage", event => {
  if (event.key === popupKey && event.newValue) popup.close();
  if (event.key === favoriteKey || event.key == null) { favorites = loadFavorites(); renderCards(); }
});
document.addEventListener("visibilitychange", () => { if (!document.hidden) refresh(); });
window.addEventListener("pageshow", event => {
  if (event.persisted) { checkPopup = true; refresh(); }
});
try { setLayout(localStorage.getItem("wnginx.layout") === "list"); } catch {}
refresh();
setInterval(() => { if (!document.hidden) refresh(); }, 15000);
