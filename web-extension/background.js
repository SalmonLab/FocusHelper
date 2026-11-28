async function toggleFocus({ id }) {
  if (id === undefined) return;
  try {
    await chrome.scripting.executeScript({ target: { tabId: id }, files: ["focus.js"] });
  } catch {
    await chrome.action.setBadgeBackgroundColor({ tabId: id, color: "#9b3030" });
    await chrome.action.setBadgeText({ tabId: id, text: "!" });
    await chrome.action.setTitle({ tabId: id, title: "FocusHelper Web を使用できないページです" });
  }
}

chrome.action.onClicked.addListener(toggleFocus);
