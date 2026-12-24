import { apiClient } from "./client";
import type { User, UpdateProfilePayload } from "../types";

export const usersApi = {
  getMe: () => apiClient.get<User>("/users/me").then((r) => r.data),
  updateMe: (payload: UpdateProfilePayload) =>
    apiClient.put<User>("/users/me", payload).then((r) => r.data),
  uploadAvatar: (file: File, signal?: AbortSignal) => {
    const form = new FormData();
    form.append("file", file);
    return apiClient.post<User>("/users/me/avatar", form, { signal }).then(response => response.data);
  },
};
