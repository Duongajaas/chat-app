import { apiClient } from "./client";
import type { ExpressionMedia, StickerPack } from "../types";
import { MAX_ATTACHMENT_BYTES } from "../utils/attachments";

export const expressionsApi = {
  stickerPacks: (signal?: AbortSignal) =>
    apiClient.get<StickerPack[]>("/expressions/sticker-packs", { signal }).then(response => response.data),
  customStickers: (signal: AbortSignal) =>
    apiClient.get<ExpressionMedia[]>("/expressions/custom-stickers", { signal }).then(response => response.data),
  createSticker: async (file: File, signal: AbortSignal) => {
    if (!file.size || file.size > MAX_ATTACHMENT_BYTES) throw new Error("Ảnh phải có dung lượng từ 1 byte đến 8 MB.");
    const form = new FormData();
    form.append("file", file);
    return (await apiClient.post<ExpressionMedia>("/expressions/custom-stickers", form, { signal, timeout: 45000 })).data;
  },
  stickerImage: (id: string, signal: AbortSignal) =>
    apiClient.get<Blob>("/expressions/custom-stickers/" + encodeURIComponent(id) + "/image",
      { responseType: "blob", signal }).then(response => response.data),
};
