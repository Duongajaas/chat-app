import { useEffect, useRef, useState } from "react";
import { extractErrorMessage } from "../api/auth";
import { expressionsApi } from "../api/expressions";
import type { ExpressionMedia, StickerPack } from "../types";
import { IMAGE_TYPES, isImageType } from "../utils/attachments";
import { isSafeExpressionUrl, type ExpressionHistory } from "../utils/expressions";
import { useReducedMotion } from "../hooks/useReducedMotion";

function CustomStickerImage({ item, size }: { item: ExpressionMedia; size: number }) {
  const container = useRef<HTMLSpanElement>(null);
  const [url, setUrl] = useState<string>();
  useEffect(() => {
    const controller = new AbortController();
    let objectUrl: string | undefined;
    const load = () => {
      void expressionsApi.stickerImage(item.id, controller.signal).then(blob => {
        if (controller.signal.aborted) return;
        objectUrl = URL.createObjectURL(blob);
        setUrl(objectUrl);
      }).catch(() => undefined);
    };
    const observer = typeof IntersectionObserver === "undefined" ? null : new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting)) { observer?.disconnect(); load(); }
    });
    if (observer && container.current) observer.observe(container.current);
    else load();
    return () => {
      observer?.disconnect();
      controller.abort();
      if (objectUrl) URL.revokeObjectURL(objectUrl);
    };
  }, [item.id]);
  return <span ref={container} className="custom-sticker-image">
    {url ? <img src={url} alt={item.name} width={size} height={size} decoding="async" /> : <span>{item.name}</span>}
  </span>;
}

export default function StickerPicker({ history, onSelect, onFavorite }: {
  history: ExpressionHistory; onSelect: (sticker: ExpressionMedia) => void; onFavorite: (id: string) => void;
}) {
  const [packs, setPacks] = useState<StickerPack[]>([]);
  const [custom, setCustom] = useState<ExpressionMedia[]>([]);
  const [active, setActive] = useState("all");
  const [query, setQuery] = useState("");
  const [error, setError] = useState("");
  const [loading, setLoading] = useState(true);
  const [attempt, setAttempt] = useState(0);
  const [preview, setPreview] = useState<ExpressionMedia | null>(null);
  const imageInput = useRef<HTMLInputElement>(null);
  const uploadRequest = useRef<AbortController>();
  const [uploading, setUploading] = useState(false);
  const [uploadError, setUploadError] = useState("");
  const [uploadStatus, setUploadStatus] = useState("");
  const reduced = useReducedMotion();
  useEffect(() => {
    const controller = new AbortController();
    setLoading(true); setError("");
    void Promise.allSettled([expressionsApi.stickerPacks(controller.signal), expressionsApi.customStickers(controller.signal)])
      .then(([builtIn, personal]) => {
        if (controller.signal.aborted) return;
        if (builtIn.status === "fulfilled") setPacks(builtIn.value);
        if (personal.status === "fulfilled") {
          const saved = personal.value;
          setCustom(current => [...current.filter(item => !saved.some(row => row.id === item.id)), ...saved]);
        }
        if (builtIn.status === "rejected" || personal.status === "rejected") setError("Không tải được đầy đủ sticker. Vui lòng thử lại.");
        setLoading(false);
      });
    return () => controller.abort();
  }, [attempt]);
  useEffect(() => () => uploadRequest.current?.abort(), []);

  async function createSticker(file?: File) {
    if (!file || uploadRequest.current) return;
    setUploadError("");
    setUploadStatus("");
    if (file.type && !isImageType(file.type)) { setUploadError("Chỉ hỗ trợ ảnh JPEG, PNG hoặc WebP."); return; }
    const controller = new AbortController();
    uploadRequest.current = controller;
    setUploading(true);
    try {
      const item = await expressionsApi.createSticker(file, controller.signal);
      if (controller.signal.aborted) return;
      setCustom(current => [item, ...current.filter(row => row.id !== item.id)]);
      setActive("custom"); setQuery(""); setPreview(null);
      setUploadStatus("Đã thêm sticker. Chọn sticker để gửi.");
    } catch (error) {
      if (!controller.signal.aborted) setUploadError(extractErrorMessage(error,
        error instanceof Error && !("isAxiosError" in error) ? error.message : "Không tạo được sticker. Vui lòng thử lại."));
    } finally {
      uploadRequest.current = undefined;
      if (!controller.signal.aborted) setUploading(false);
    }
  }

  const all = [...packs.flatMap(pack => pack.stickers), ...custom];
  const pool = active === "recent" ? history.recentStickers.map(id => all.find(item => item.id === id)).filter((item): item is ExpressionMedia => !!item)
    : active === "favorites" ? all.filter(item => history.favoriteStickers.includes(item.id))
    : active === "all" ? all : all.filter(item => item.packId === active);
  const visible = pool.filter(item => item.name.toLocaleLowerCase("vi").includes(query.toLocaleLowerCase("vi")));
  return <section className="sticker-picker" aria-label="Chọn sticker">
    <input autoFocus type="search" aria-label="Tìm sticker" placeholder="Tìm sticker…" value={query} onChange={event => setQuery(event.target.value)} />
    <div className="sticker-picker__create">
      <input type="file" ref={imageInput} aria-label="Ảnh làm sticker" accept={IMAGE_TYPES.join(",")} hidden onChange={event => {
        const file = event.currentTarget.files?.[0];
        event.currentTarget.value = "";
        void createSticker(file);
      }} />
      <button type="button" className="btn btn-secondary" disabled={uploading} onClick={() => imageInput.current?.click()}>
        {uploading ? "Đang tạo sticker…" : "Tạo sticker từ ảnh"}
      </button>
      {uploadStatus && <small role="status">{uploadStatus}</small>}
      {uploadError && <small role="alert">{uploadError}</small>}
    </div>
    <div className="expression-filters" role="group" aria-label="Bộ sticker">
      {[{ id: "all", name: "Tất cả" }, { id: "custom", name: "Sticker của tôi" }, { id: "recent", name: "Gần đây" }, { id: "favorites", name: "Yêu thích" }, ...packs].map(pack =>
        <button type="button" key={pack.id} aria-pressed={active === pack.id} onClick={() => { setActive(pack.id); setPreview(null); }}>{pack.name}</button>)}
    </div>
    {loading && <p role="status">Đang tải sticker…</p>}
    {error && <div role="alert"><p>{error}</p><button type="button" onClick={() => setAttempt(value => value + 1)}>Thử lại</button></div>}
    {!loading && !error && !visible.length && <p role="status">Chưa có sticker trong mục này.</p>}
    <div className="sticker-grid">
      {visible.map(item => {
        const thumbnail = item.thumbnailUrl ?? item.url;
        if (item.provider !== "custom" && !isSafeExpressionUrl(thumbnail, "local")) return null;
        return <div className="sticker-tile" key={item.id}>
          <button type="button" className="sticker-tile__send" aria-label={`Gửi sticker ${item.name}`} onClick={() => onSelect(item)}>
            {item.provider === "custom" ? <CustomStickerImage item={item} size={96} />
              : <img src={thumbnail ?? undefined} alt={item.name} loading="lazy" width={96} height={96} />}
          </button>
          <div className="sticker-tile__tools">
            <button type="button" aria-label={`Xem trước ${item.name}`} onClick={() => setPreview(item)}>Xem</button>
            <button type="button" aria-label={`Yêu thích ${item.name}`} aria-pressed={history.favoriteStickers.includes(item.id)} onClick={() => onFavorite(item.id)}>
              {history.favoriteStickers.includes(item.id) ? "♥" : "♡"}
            </button>
          </div>
        </div>;
      })}
    </div>
    {preview && <div className="sticker-preview" aria-label={`Xem trước ${preview.name}`}>
      {preview.provider === "custom" ? <CustomStickerImage key={preview.id} item={preview} size={120} />
        : isSafeExpressionUrl(reduced ? preview.thumbnailUrl : preview.url, "local") &&
        <img src={(reduced ? preview.thumbnailUrl : preview.url) ?? undefined} alt={preview.name} width={120} height={120} />}
      <div><strong>{preview.name}</strong><button type="button" onClick={() => onSelect(preview)}>Gửi sticker</button>
        <button type="button" onClick={() => setPreview(null)}>Đóng xem trước</button></div>
    </div>}
    <small className="expression-credit">Bộ sticker gốc của ChatApp</small>
  </section>;
}
