const lootUI = {
  client: document.querySelector("#lootClient"),
  search: document.querySelector("#lootSearch"),
  status: document.querySelector("#lootStatus"),
  clients: document.querySelector("#lootClients"),
};
let lootClients = [];
let lootTimer;

function lootLabel(client) {
  return client.name || (client.character_id ? `Character ${client.character_id}` : client.ip || client.id);
}

function lootText(tag, text, className = "") {
  const element = document.createElement(tag);
  element.textContent = text;
  element.className = className;
  return element;
}

function renderLoot() {
  const query = lootUI.search.value.trim().toLocaleLowerCase();
  lootUI.clients.replaceChildren();
  for (const client of lootClients) {
    if (lootUI.client.value && lootUI.client.value !== client.id) continue;
    const section = document.createElement("section");
    section.className = "panel loot-client";
    section.append(lootText("h2", lootLabel(client)));
    section.append(lootText("p", `${client.ip || client.id}${client.character_id ? ` / ${client.character_id}` : ""}`, "muted"));
    const snapshot = client.state;
    let warning = client.error;
    if (snapshot) {
      if (snapshot.capture_error) warning = snapshot.capture_error;
      else if (snapshot.identity_conflict) warning = "Character identity conflict. Loot hidden until capture recovers.";
      else if (snapshot.degraded) warning = `Capture gap: ${snapshot.degraded_reason || "observations may be incomplete"}. Loot hidden until capture recovers.`;
      else if (!snapshot.active) warning = "Capture stopped. No current visibility.";
    }
    if (warning || !snapshot) {
      section.append(lootText("p", warning || "Loot snapshot unavailable.", "message error"));
      lootUI.clients.append(section);
      continue;
    }
    if (snapshot.ground_loot_truncated) {
      section.append(lootText("p", "Airgetlam reached its item limit. This list is incomplete.", "message error"));
    }
    const items = snapshot.ground_loot.filter((item) => {
      const info = item.info || {};
      return !query || `${info.item_name_english || ""} ${info.item_name || ""} ${info.item_id || ""}`.toLocaleLowerCase().includes(query);
    });
    section.append(lootText("p", `${items.length} of ${snapshot.ground_loot.length} observed items`, "muted"));
    if (!items.length) {
      section.append(lootText("p", query ? "No items match this search." : "No ground items observed for this character.", "muted"));
    }
    const list = document.createElement("ul");
    list.className = "loot-items";
    for (const item of items) {
      const row = document.createElement("li");
      const info = item.info || {};
      row.append(lootText("strong", info.item_name_english || info.item_name || `Unknown item ${info.item_id || "(no ID)"}`));
      row.append(lootText("span", `Quantity: ${info.amount ?? "unknown"} / Item ${info.item_id ?? "unknown"}`));
      const position = item.position_known
        ? `Region ${info.region ?? "unknown"} / X ${info.x ?? 0}, Y ${info.y ?? 0}`
        : "Position unknown";
      row.append(lootText("small", `${position} / Entity ${item.entity_id || "unknown"}`));
      list.append(row);
    }
    section.append(list);
    lootUI.clients.append(section);
  }
}

async function refreshLoot() {
  clearTimeout(lootTimer);
  try {
    const response = await fetch("/api/loot", { cache: "no-store", signal: AbortSignal.timeout(8000) });
    if (!response.ok) throw new Error((await response.text()).trim() || `Request failed (${response.status})`);
    const data = await response.json();
    if (data.version !== 2 || !Array.isArray(data.clients)) throw new Error("Invalid Looted ground-loot response.");
    lootClients = data.clients;
    const selected = lootUI.client.value;
    lootUI.client.replaceChildren(new Option("All characters", ""));
    for (const client of lootClients) {
      lootUI.client.add(new Option(`${lootLabel(client)} (${client.ip || client.id})`, client.id));
    }
    if (lootClients.some((client) => client.id === selected)) lootUI.client.value = selected;
    const failed = lootClients.filter((client) => client.error || !client.state || !client.state.active ||
      client.state.degraded || client.state.identity_conflict || client.state.capture_error).length;
    lootUI.status.textContent = lootClients.length
      ? `${lootClients.length} clients / Updated ${new Date().toLocaleTimeString()}${failed ? ` / ${failed} unavailable or degraded` : ""}`
      : "No capture clients detected. Start capture in Airgetlam.";
    lootUI.status.className = `message ${failed ? "error" : "success"}`;
    renderLoot();
  } catch (error) {
    lootClients = [];
    lootUI.clients.replaceChildren();
    lootUI.status.textContent = `Ground loot unavailable: ${error.message}. Previous items hidden; retrying.`;
    lootUI.status.className = "message error";
  } finally {
    lootTimer = setTimeout(refreshLoot, 2000);
  }
}

lootUI.client.addEventListener("change", renderLoot);
lootUI.search.addEventListener("input", renderLoot);
refreshLoot();
