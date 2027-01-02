import { useEffect, useState, type ChangeEvent } from 'react';
import { compressPhoto, type CompressedPhoto } from './compressPhoto';

interface PhotoPickerProps {
  /** 長邊上限（像素）。 */
  maxDimension?: number;
  onChange?: (photo: CompressedPhoto | null) => void;
}

/** 選一張照片，先縮小壓縮成 JPEG，再顯示預覽。 */
export default function PhotoPicker({ maxDimension = 1200, onChange }: PhotoPickerProps) {
  const [photo, setPhoto] = useState<CompressedPhoto | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');

  // 換照片或卸載時釋放上一張的預覽網址。
  useEffect(() => () => {
    if (photo) URL.revokeObjectURL(photo.previewUrl);
  }, [photo]);

  async function handleChange(e: ChangeEvent<HTMLInputElement>) {
    const input = e.currentTarget;
    const file = input.files?.[0];
    input.value = ''; // 讓同一張照片可以再選一次
    if (!file) return;
    setBusy(true);
    setError('');
    try {
      const next = await compressPhoto(file, maxDimension);
      setPhoto(next);
      onChange?.(next);
    } catch (err) {
      setError((err as Error).message);
    } finally {
      setBusy(false);
    }
  }

  function clear() {
    setPhoto(null);
    onChange?.(null);
  }

  return (
    <div className="photo-picker">
      <label>
        {photo ? '換一張照片' : '選擇照片'}
        <input type="file" accept="image/*" onChange={handleChange} disabled={busy} />
      </label>
      {busy && <p role="status">正在壓縮照片…</p>}
      {error && <p role="alert">{error}</p>}
      {photo && (
        <figure>
          <img src={photo.previewUrl} alt={photo.original.name} style={{ maxWidth: '100%', height: 'auto' }} />
          <figcaption>
            {photo.width}×{photo.height}，{Math.round(photo.original.size / 1024)} KB → {Math.round(photo.blob.size / 1024)} KB
            <button type="button" onClick={clear}>移除</button>
          </figcaption>
        </figure>
      )}
    </div>
  );
}
