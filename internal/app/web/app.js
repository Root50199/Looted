const state = {
  settings: null,
  catalog: null,
  activeSlot: "",
  activeListID: "",
};

const elements = {
  connectionStatus: document.querySelector("#connectionStatus"),
  airgetlamURL: document.querySelector("#airgetlamURL"),
  refreshCatalog: document.querySelector("#refreshCatalog"),
  slotTabs: document.querySelector("#slotTabs"),
  sublistTabs: document.querySelector("#sublistTabs"),
  addSlot: document.querySelector("#addSlot"),
  effectSearch: document.querySelector("#effectSearch"),
  catalogCount: document.querySelector("#catalogCount"),
  catalogMessage: document.querySelector("#catalogMessage"),
  listContext: document.querySelector("#listContext"),
  effectRows: document.querySelector("#effectRows"),
  highlightMasterwork: document.querySelector("#highlightMasterwork"),
  highlightFigures: document.querySelector("#highlightFigures"),
  ignoreForm: document.querySelector("#ignoreForm"),
  ignoreItemID: document.querySelector("#ignoreItemID"),
  ignoredItems: document.querySelector("#ignoredItems"),
  saveSettings: document.querySelector("#saveSettings"),
  saveStatus: document.querySelector("#saveStatus"),
};

async function request(path, options = {}) {
  const response = await fetch(path, options);
  if (!response.ok) {
    const message = (await response.text()).trim();
    throw new Error(message || `Request failed (${response.status})`);
  }
  return response.json();
}

function setStatus(message, kind = "") {
  elements.connectionStatus.textContent = message;
  elements.connectionStatus.className = `status ${kind}`.trim();
}

function preferenceFor(slot, listID, effectID) {
  const bySlot = state.settings.preferences[slot] || {};
  const byList = bySlot[listID] || {};
  return byList[effectID] || { importance: 0 };
}

function escapeHTML(value) {
  return String(value).replace(/[&<>"']/g, (character) => ({
    "&": "&amp;",
    "<": "&lt;",
    ">": "&gt;",
    '"': "&quot;",
    "'": "&#39;",
  })[character]);
}

function slotViewFor(slot) {
  const catalogSlot = state.catalog?.slot_views?.find((view) => view.id === slot);
  if (catalogSlot) return catalogSlot;
  return {
    id: slot,
    label: slot,
    shared_effects: [],
    sublists: [{
      id: "all",
      label: "All reforges",
      effects: (state.catalog?.effects || []).filter((effect) => effect.feature_enabled),
    }],
  };
}

function listsFor(slot) {
  if (!state.catalog) return [{ id: "all", label: "All reforges", effects: [] }];
  const view = slotViewFor(slot);
  const groups = view.sublists || [];
  if (groups.length === 1 && !(view.shared_effects || []).length) {
    return groups;
  }
  return [
    { id: "shared", label: "Shared", effects: view.shared_effects || [] },
    ...groups,
  ];
}

function renderSlotTabs() {
  elements.slotTabs.replaceChildren();
  for (const slot of state.settings.slots) {
    const button = document.createElement("button");
    button.type = "button";
    button.className = `tab ${slot === state.activeSlot ? "active" : ""}`.trim();
    button.setAttribute("role", "tab");
    button.setAttribute("aria-selected", String(slot === state.activeSlot));
    button.textContent = slot;
    button.addEventListener("click", () => {
      state.activeSlot = slot;
      state.activeListID = "";
      renderSlotTabs();
      renderSublistTabs();
      renderCatalog();
    });
    elements.slotTabs.append(button);
  }
}

function renderSublistTabs() {
  const lists = listsFor(state.activeSlot);
  if (!lists.some((list) => list.id === state.activeListID)) {
    state.activeListID = lists[0]?.id || "";
  }
  elements.sublistTabs.replaceChildren();
  for (const list of lists) {
    const button = document.createElement("button");
    button.type = "button";
    button.className = `tab sublist-tab ${list.id === state.activeListID ? "active" : ""}`.trim();
    button.setAttribute("role", "tab");
    button.setAttribute("aria-selected", String(list.id === state.activeListID));
    button.textContent = `${list.label} (${list.effects.length})`;
    button.addEventListener("click", () => {
      state.activeListID = list.id;
      renderSublistTabs();
      renderCatalog();
    });
    elements.sublistTabs.append(button);
  }
}

function renderIgnoredItems() {
  elements.ignoredItems.replaceChildren();
  for (const id of state.settings.ignored_item_ids) {
    const item = document.createElement("li");
    const value = document.createElement("span");
    value.textContent = `Item ${id}`;
    const remove = document.createElement("button");
    remove.type = "button";
    remove.className = "text-button";
    remove.textContent = "Remove";
    remove.setAttribute("aria-label", `Remove item ${id} from ignore list`);
    remove.addEventListener("click", () => {
      state.settings.ignored_item_ids = state.settings.ignored_item_ids.filter((itemID) => itemID !== id);
      renderIgnoredItems();
      markDirty();
    });
    item.append(value, remove);
    elements.ignoredItems.append(item);
  }
  if (state.settings.ignored_item_ids.length === 0) {
    const empty = document.createElement("li");
    empty.className = "muted";
    empty.textContent = "No ignored IDs yet.";
    elements.ignoredItems.append(empty);
  }
}

function renderCatalog() {
  const lists = listsFor(state.activeSlot);
  const currentList = lists.find((list) => list.id === state.activeListID);
  const allEffects = currentList?.effects || [];
  const query = elements.effectSearch.value.trim().toLocaleLowerCase();
  const visible = allEffects.filter((effect) => {
    const haystack = `${effect.name} ${effect.code}`.toLocaleLowerCase();
    return !query || haystack.includes(query);
  });
  elements.catalogCount.textContent = `${visible.length} of ${allEffects.length} reforges`;
  elements.listContext.textContent = currentList
    ? `${state.activeSlot} · ${currentList.label}${currentList.id === "shared" ? " — applies across every sublist" : ""}`
    : state.activeSlot;
  elements.effectRows.replaceChildren();
  for (const effect of visible) {
    const preference = preferenceFor(state.activeSlot, state.activeListID, effect.id);
    const row = document.createElement("tr");
    row.dataset.effectId = String(effect.id);
    row.innerHTML = `
      <td><strong>${escapeHTML(effect.name || effect.code)}</strong><small>${escapeHTML(effect.code)} · #${effect.id}</small></td>
      <td>${effect.base_max_level || "—"}</td>
      <td><select class="importance" aria-label="Importance for ${escapeHTML(effect.name || effect.code)}">
        ${[0, 1, 2, 3, 4, 5].map((level) => `<option value="${level}" ${preference.importance === level ? "selected" : ""}>${level}${level === 0 ? " · Ignore" : ""}</option>`).join("")}
      </select></td>
      <td><input class="only-score-if-paired" type="checkbox"
        aria-label="Only score ${escapeHTML(effect.name || effect.code)} if paired with other important line"
        ${(preference.only_score_if_paired ?? state.catalog.pairing_default_effect_ids.includes(effect.id)) ? "checked" : ""}></td>
      <td><input class="only-score-at-max-rank" type="checkbox"
        aria-label="Only score ${escapeHTML(effect.name || effect.code)} at max rank"
        title="Requires the normal maximum level, not the limit-break maximum"
        ${preference.only_score_at_max_rank ? "checked" : ""}></td>
    `;
    row.addEventListener("change", (event) => {
      const field = event.target;
      const id = Number(row.dataset.effectId);
      const bySlot = state.settings.preferences[state.activeSlot] ||= {};
      const byList = bySlot[state.activeListID] ||= {};
      const current = byList[id] || { importance: 0 };
      if (field.matches(".importance")) {
        current.importance = Number(field.value);
      } else if (field.matches(".only-score-if-paired")) {
        current.only_score_if_paired = field.checked;
      } else if (field.matches(".only-score-at-max-rank")) {
        current.only_score_at_max_rank = field.checked;
      }
      byList[id] = current;
      markDirty();
    });
    elements.effectRows.append(row);
  }
  if (visible.length === 0) {
    const row = document.createElement("tr");
    const cell = document.createElement("td");
    cell.colSpan = 5;
    cell.className = "muted";
    cell.textContent = query ? "No reforges match this search in the selected list." : "No reforges are shared across every type in this slot.";
    row.append(cell);
    elements.effectRows.append(row);
  }
}

function markDirty() {
  elements.saveStatus.textContent = "Unsaved changes.";
  elements.saveStatus.className = "dirty";
}

async function loadCatalog() {
  elements.catalogMessage.textContent = "Loading the Airgetlam reforge catalog…";
  elements.catalogMessage.className = "message";
  try {
    state.catalog = await request("/api/reforges");
    elements.catalogMessage.textContent = `Loaded ${state.catalog.effects.length} reforges (${state.catalog.locale || "client catalog"}).`;
    elements.catalogMessage.className = "message success";
    setStatus("Airgetlam connected", "online");
    renderSublistTabs();
    renderCatalog();
  } catch (error) {
    state.catalog = null;
    elements.catalogMessage.textContent = error.message;
    elements.catalogMessage.className = "message error";
    elements.catalogCount.textContent = "";
    elements.effectRows.replaceChildren();
    setStatus("Airgetlam unavailable", "offline");
  }
}

async function saveSettings() {
  const url = elements.airgetlamURL.value.trim();
  if (!url) {
    elements.airgetlamURL.setCustomValidity("Enter the Airgetlam service URL.");
    elements.airgetlamURL.reportValidity();
    return;
  }
  elements.airgetlamURL.setCustomValidity("");
  const settings = {
    ...state.settings,
    airgetlam_url: url,
    highlights: {
      masterwork: elements.highlightMasterwork.checked,
      figures: elements.highlightFigures.checked,
    },
  };
  elements.saveSettings.disabled = true;
  try {
    state.settings = await request("/api/settings", {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(settings),
    });
    elements.airgetlamURL.value = state.settings.airgetlam_url;
    elements.saveStatus.textContent = "Preferences saved.";
    elements.saveStatus.className = "muted";
    await loadCatalog();
  } catch (error) {
    elements.saveStatus.textContent = `Could not save: ${error.message}`;
    elements.saveStatus.className = "error-text";
  } finally {
    elements.saveSettings.disabled = false;
  }
}

async function start() {
  try {
    state.settings = await request("/api/settings");
    state.activeSlot = state.settings.slots[0];
    elements.airgetlamURL.value = state.settings.airgetlam_url;
    elements.highlightMasterwork.checked = state.settings.highlights.masterwork;
    elements.highlightFigures.checked = state.settings.highlights.figures;
    renderSlotTabs();
    renderSublistTabs();
    renderIgnoredItems();
    await loadCatalog();
  } catch (error) {
    setStatus(`Looted setup error: ${error.message}`, "offline");
    elements.catalogMessage.textContent = "Could not load Looted settings.";
    elements.catalogMessage.className = "message error";
  }
}

elements.effectSearch.addEventListener("input", renderCatalog);
document.querySelector("#openGroundLoot").addEventListener("click", (event) => {
  event.preventDefault();
  const popup = window.open("/loot.html", "looted-ground-loot", "popup,width=820,height=720,resizable=yes,scrollbars=yes");
  document.querySelector("#lootPopoutStatus").textContent = popup
    ? ""
    : "Popup blocked. Allow popups for Looted, or open the link in a new tab.";
  if (popup) popup.focus();
});
elements.refreshCatalog.addEventListener("click", loadCatalog);
elements.saveSettings.addEventListener("click", saveSettings);
elements.airgetlamURL.addEventListener("input", markDirty);
elements.highlightMasterwork.addEventListener("change", markDirty);
elements.highlightFigures.addEventListener("change", markDirty);

elements.addSlot.addEventListener("click", () => {
  const name = window.prompt("Name this equipment slot:");
  if (!name || !name.trim()) return;
  if (state.settings.slots.some((slot) => slot.toLocaleLowerCase() === name.trim().toLocaleLowerCase())) {
    window.alert("That slot already exists.");
    return;
  }
  if (state.settings.slots.length >= 64) {
    window.alert("Looted supports up to 64 equipment slots.");
    return;
  }
  state.settings.slots.push(name.trim());
  state.activeSlot = name.trim();
  state.activeListID = "";
  renderSlotTabs();
  renderSublistTabs();
  renderCatalog();
  markDirty();
});

elements.ignoreForm.addEventListener("submit", (event) => {
  event.preventDefault();
  const id = Number(elements.ignoreItemID.value);
  if (!Number.isSafeInteger(id) || id <= 0) {
    elements.ignoreItemID.setCustomValidity("Enter a positive whole item ID.");
    elements.ignoreItemID.reportValidity();
    return;
  }
  elements.ignoreItemID.setCustomValidity("");
  if (!state.settings.ignored_item_ids.includes(id)) {
    state.settings.ignored_item_ids.push(id);
    state.settings.ignored_item_ids.sort((a, b) => a - b);
    renderIgnoredItems();
    markDirty();
  }
  elements.ignoreItemID.value = "";
});

start();
