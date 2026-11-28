chrome.action.onClicked.addListener(async ({ id }) => {
  if (id === undefined) return;
  const message = "focushelper-toggle";
  try {
    try {
      await chrome.tabs.sendMessage(id, message);
    } catch {
      await chrome.scripting.executeScript({ target: { tabId: id }, files: ["focus.js"] });
      await chrome.tabs.sendMessage(id, message);
    }
  } catch {
    await chrome.action.setBadgeBackgroundColor({ tabId: id, color: "#9b3030" });
    await chrome.action.setBadgeText({ tabId: id, text: "!" });
    await chrome.action.setTitle({ tabId: id, title: "FocusHelper Web を使用できないページです" });
  }
});
