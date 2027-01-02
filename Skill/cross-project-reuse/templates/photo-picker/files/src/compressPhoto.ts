// 來源：Outfit/src/utils/assets.ts 的 processPhoto()，拿掉顏色輪廓特徵與照片庫相關部分。

export interface CompressedPhoto {
  /** 縮小後的 JPEG。 */
  blob: Blob;
  /** 選取時的原始檔案。 */
  original: File;
  /** blob 的 blob: 網址，不用時要 URL.revokeObjectURL()。 */
  previewUrl: string;
  width: number;
  height: number;
}

function loadImage(src: string): Promise<HTMLImageElement> {
  return new Promise((resolve, reject) => {
    const el = new Image();
    el.onload = () => resolve(el);
    el.onerror = () => reject(new Error('無法解碼圖片'));
    el.src = src;
  });
}

/**
 * 把選取或拍攝的照片縮到長邊不超過 maxDimension 的 JPEG（同時去除 EXIF 定位）。
 * 瀏覽器無法解碼（例如 Chrome 開 HEIC）時直接回報，不產生一張打不開的照片。
 */
export async function compressPhoto(file: File, maxDimension = 1200, quality = 0.84): Promise<CompressedPhoto> {
  const source = URL.createObjectURL(file);
  try {
    const img = await loadImage(source).catch(() => {
      throw new Error(
        /hei[cf]/i.test(`${file.type} ${file.name}`)
          ? `「${file.name}」是 HEIC，這個瀏覽器打不開；請用 iPhone／Mac 的 Safari 上傳，或先轉成 JPG`
          : `「${file.name}」不是可讀取的圖片`
      );
    });
    const scale = Math.min(1, maxDimension / Math.max(img.naturalWidth, img.naturalHeight));
    const canvas = document.createElement('canvas');
    canvas.width = Math.max(1, Math.round(img.naturalWidth * scale));
    canvas.height = Math.max(1, Math.round(img.naturalHeight * scale));
    const ctx = canvas.getContext('2d');
    if (!ctx) throw new Error('瀏覽器無法處理圖片');
    // 去背 PNG 轉 JPEG 時透明處會變黑，先鋪白底。
    ctx.fillStyle = '#ffffff';
    ctx.fillRect(0, 0, canvas.width, canvas.height);
    ctx.drawImage(img, 0, 0, canvas.width, canvas.height);
    const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, 'image/jpeg', quality));
    if (!blob) throw new Error(`「${file.name}」壓縮失敗`);
    return {
      blob,
      original: file,
      previewUrl: URL.createObjectURL(blob),
      width: canvas.width,
      height: canvas.height,
    };
  } finally {
    URL.revokeObjectURL(source);
  }
}
