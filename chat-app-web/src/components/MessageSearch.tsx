import { useEffect, useRef, useState, type FormEvent } from "react";
import { extractErrorMessage } from "../api/auth";
import { messagesApi } from "../api/messages";
import { useChatStore } from "../store/chatStore";
import type { ChatMessage, MessageSearchPage, MessageSearchResult } from "../types";
import { CloseIcon } from "./icons";

const emptyPage: MessageSearchPage = { items: [], nextCursor: null };
const dateFormat = new Intl.DateTimeFormat("vi-VN", { dateStyle: "short", timeStyle: "short" });

function snippet(content: string, query: string) {
  const match = content.toLocaleLowerCase("vi").indexOf(query.toLocaleLowerCase("vi"));
  const start = Math.max(0, match - 35);
  const end = Math.max(start + 140, match + query.length);
  return (start ? "…" : "") + content.slice(start, end) + (end < content.length ? "…" : "");
}

export function MessageSearch({ conversationId, accountId, onClose, onOpen }: {
  conversationId: string;
  accountId?: string;
  onClose: () => void;
  onOpen: (targetId: string, messages: ChatMessage[]) => void;
}) {
  const [query, setQuery] = useState("");
  const [submitted, setSubmitted] = useState("");
  const [page, setPage] = useState(emptyPage);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const request = useRef<AbortController>();
  const deleted = useChatStore(state => state.deletedMessageIds);
  const hidden = useChatStore(state => state.hiddenMessageIds);
  const items = page.items.filter(item => !deleted[item.id] && !hidden[item.id]);
  useEffect(() => () => request.current?.abort(), []);

  async function run<T>(work: (signal: AbortSignal) => Promise<T>, apply: (result: T) => void, fallback: string) {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    setBusy(true); setError("");
    try {
      const result = await work(controller.signal);
      if (!controller.signal.aborted) apply(result);
    } catch (cause) {
      if (!controller.signal.aborted) setError(extractErrorMessage(cause, fallback));
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  function find(keyword: string, before: number | null) {
    return run(signal => messagesApi.search(conversationId, keyword, before, signal), result => {
      setPage(current => ({ ...result, items: before == null ? result.items : [...current.items, ...result.items] }));
    }, "Không thể tìm tin nhắn. Vui lòng thử lại.");
  }

  function submit(event: FormEvent) {
    event.preventDefault();
    const keyword = query.trim();
    if (!keyword) return;
    setSubmitted(keyword); setPage(emptyPage);
    void find(keyword, null);
  }

  function open(item: MessageSearchResult) {
    void run(signal => messagesApi.around(conversationId, item.id, signal), messages => {
      const { deletedMessageIds, hiddenMessageIds } = useChatStore.getState();
      if (deletedMessageIds[item.id] || hiddenMessageIds[item.id]) {
        setError("Tin nhắn không còn khả dụng.");
        return;
      }
      onOpen(item.id, messages);
    }, "Không thể mở tin nhắn. Vui lòng thử lại.");
  }

  return <section className="message-search" aria-label="Tìm tin nhắn" onKeyDown={event => {
    if (event.key === "Escape") { event.stopPropagation(); onClose(); }
  }}>
    <form role="search" className="message-search__form" onSubmit={submit}>
      <input type="search" autoFocus aria-label="Từ khóa tin nhắn" placeholder="Tìm nội dung tin nhắn…" maxLength={120}
        value={query} onChange={event => {
          request.current?.abort();
          setQuery(event.target.value); setSubmitted(""); setPage(emptyPage); setBusy(false); setError("");
        }} />
      <button type="submit" className="btn btn-secondary" disabled={!query.trim()}>Tìm</button>
      <button type="button" className="icon-btn" aria-label="Đóng tìm tin nhắn" onClick={onClose}><CloseIcon /></button>
    </form>
    {busy && <small role="status">Đang tải…</small>}
    {error && <small role="alert">{error}</small>}
    {!busy && !error && submitted && !items.length && page.nextCursor == null && <small role="status">Không tìm thấy tin nhắn.</small>}
    {(items.length > 0 || page.nextCursor != null) && <div className="message-search__results">
      {items.map(item => <button key={item.id} type="button" className="message-search__result" onClick={() => open(item)}>
        <span><strong>{item.senderId === accountId ? "Bạn" : item.senderName || "Người dùng"}</strong>
          <time dateTime={item.createdAt}>{dateFormat.format(new Date(item.createdAt))}</time></span>
        <span>{snippet(item.content, submitted)}</span>
      </button>)}
      {page.nextCursor != null && <button type="button" className="btn btn-secondary" disabled={busy}
        onClick={() => void find(submitted, page.nextCursor)}>Xem thêm kết quả</button>}
    </div>}
  </section>;
}
