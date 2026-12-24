export const MAX_AVATAR_BYTES = 5 * 1024 * 1024;
const AVATAR_TYPES = new Set(["image/jpeg", "image/png", "image/webp"]);

export function resolveAvatarUrl(src: string, apiBase: string): string {
  if (!src.startsWith("/api/")) return src;
  return apiBase.replace(/\/api\/?$/, "").replace(/\/$/, "") + src;
}

export async function prepareAvatar(file: File): Promise<File> {
  if (!AVATAR_TYPES.has(file.type) || file.size === 0 || file.size > MAX_AVATAR_BYTES) {
    throw new Error("Chọn ảnh JPEG, PNG hoặc WebP có dung lượng tối đa 5 MB.");
  }

  let image: ImageBitmap;
  try {
    image = await createImageBitmap(file);
  } catch {
    throw new Error("Không đọc được ảnh. Hãy chọn một ảnh JPEG, PNG hoặc WebP hợp lệ.");
  }

  try {
    const scale = Math.min(1, 512 / Math.max(image.width, image.height));
    const canvas = document.createElement("canvas");
    canvas.width = Math.max(1, Math.round(image.width * scale));
    canvas.height = Math.max(1, Math.round(image.height * scale));
    const context = canvas.getContext("2d");
    if (!context) throw new Error("Trình duyệt không thể xử lý ảnh. Hãy thử lại.");
    context.drawImage(image, 0, 0, canvas.width, canvas.height);
    const blob = await new Promise<Blob>((resolve, reject) => {
      canvas.toBlob(value => value ? resolve(value) : reject(new Error("Không thể xử lý ảnh đại diện.")), "image/webp", 0.9);
    });
    return new File([blob], "avatar.webp", { type: blob.type });
  } finally {
    image.close();
  }
}
