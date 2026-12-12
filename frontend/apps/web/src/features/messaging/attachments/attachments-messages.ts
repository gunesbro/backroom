import type { Messages } from '@backroom/i18n';

// Turkish texts taken verbatim from docs/design where they show them: Main ("İndir" on a file card, "Dosya ekle") and
// the add menu of MainDark ("Dosya yükle", "en fazla 100 MB"), Forward ("Ekli dosya da paylaşılacak."). Every other
// text is a proposal the owner approves in review (listed in the pull request), marked below.
export type AttachmentKey =
  // From the design:
  | 'download'
  | 'attachFile'
  | 'limitHint'
  // Proposals (not in the design):
  | 'filesLabel'
  | 'downloadFile'
  | 'downloading'
  | 'trayLabel'
  | 'statusUploading'
  | 'statusChecking'
  | 'statusReady'
  | 'statusFailed'
  | 'announceReady'
  | 'announceFailed'
  | 'removeFile'
  | 'cancelUpload'
  | 'retry'
  | 'dropHint'
  | 'scheduledNote'
  | 'tooLarge'
  | 'empty'
  | 'tooMany'
  | 'nameInvalid'
  | 'rateLimited'
  | 'quotaExceeded'
  | 'quotaExceededUsage'
  | 'quotaLine'
  | 'expired'
  | 'rejected'
  | 'typeMismatch'
  | 'forbidden'
  | 'unavailable'
  | 'stillChecking'
  | 'uploadFailed'
  | 'downloadFailed'
  | 'downloadGone'
  | 'downloadScanning'
  | 'deleteFile'
  | 'deleteConfirm'
  | 'deleteYes'
  | 'deleteNo'
  | 'deleteFailed'
  | 'kindDocument'
  | 'kindImage'
  | 'kindSpreadsheet'
  | 'kindArchive'
  | 'kindOther'
  | 'sizeBytes'
  | 'sizeKb'
  | 'sizeMb'
  | 'sizeGb'
  | 'forwardNote'
  | 'fileOnlyMore'
  | 'longTextOffer'
  | 'longTextPlain'
  | 'longTextButton'
  | 'longTextConverted'
  | 'longTextUndo'
  | 'longTextRestored'
  | 'longTextDefaultName';

export const attachmentMessages: Messages<AttachmentKey> = {
  en: {
    download: 'Download',
    attachFile: 'Attach file',
    limitHint: 'Up to 100 MB per file',
    filesLabel: 'Files',
    downloadFile: 'Download {name}',
    downloading: 'Downloading…',
    trayLabel: 'Files to send',
    statusUploading: 'Uploading…',
    statusChecking: 'Checking…',
    statusReady: 'Ready',
    statusFailed: 'Failed',
    announceReady: '{name} is ready.',
    announceFailed: '{name} could not be uploaded.',
    removeFile: 'Remove {name}',
    cancelUpload: 'Cancel upload of {name}',
    retry: 'Try again',
    dropHint: 'Drop files to attach them',
    scheduledNote: 'Scheduled messages cannot carry files yet. Send the message now or remove the files.',
    tooLarge: '{name} is larger than 100 MB.',
    empty: '{name} is empty.',
    tooMany: 'A message can carry at most 10 files.',
    nameInvalid: 'This file name cannot be used. Rename the file and try again.',
    rateLimited: 'Too many uploads. Try again in {seconds} seconds.',
    quotaExceeded: 'There is no storage space left for this organization.',
    quotaExceededUsage: 'There is not enough storage space left: {used} of {quota} is used.',
    quotaLine: '{used} of {quota} used',
    expired: 'The upload took too long and was cancelled. Try again.',
    rejected: 'This file was blocked by the security check.',
    typeMismatch: 'The file does not match its type.',
    forbidden: 'You cannot upload files here.',
    unavailable: 'Files are not available right now.',
    stillChecking: 'The security check is taking longer than usual.',
    uploadFailed: 'The upload failed.',
    downloadFailed: 'The file could not be downloaded.',
    downloadGone: 'This file is no longer available.',
    downloadScanning: 'This file is still being checked.',
    deleteFile: 'Delete {name}',
    deleteConfirm: 'Delete {name} for everyone?',
    deleteYes: 'Delete',
    deleteNo: 'Cancel',
    deleteFailed: 'The file could not be deleted.',
    kindDocument: 'Document',
    kindImage: 'Image',
    kindSpreadsheet: 'Spreadsheet',
    kindArchive: 'Archive',
    kindOther: 'File',
    sizeBytes: '{value} B',
    sizeKb: '{value} KB',
    sizeMb: '{value} MB',
    sizeGb: '{value} GB',
    forwardNote: 'The attached files will be shared too.',
    fileOnlyMore: '{name} and {count} more',
    longTextOffer: 'This message is over 4,000 characters. You can attach the text as a .txt file instead.',
    longTextPlain: 'The file holds plain text: bold, italic and strikethrough are not kept.',
    longTextButton: 'Attach as .txt file',
    longTextConverted: 'The text is attached as {name}. Add a short message if you like, then send.',
    longTextUndo: 'Put the text back',
    longTextRestored: 'The text is back in the message box.',
    longTextDefaultName: 'Long message',
  },
  tr: {
    download: 'İndir',
    attachFile: 'Dosya ekle',
    limitHint: 'Dosya başına en fazla 100 MB',
    filesLabel: 'Dosyalar',
    downloadFile: '{name} dosyasını indir',
    downloading: 'İndiriliyor…',
    trayLabel: 'Gönderilecek dosyalar',
    statusUploading: 'Yükleniyor…',
    statusChecking: 'Kontrol ediliyor…',
    statusReady: 'Hazır',
    statusFailed: 'Başarısız',
    announceReady: '{name} hazır.',
    announceFailed: '{name} yüklenemedi.',
    removeFile: '{name} dosyasını kaldır',
    cancelUpload: '{name} yüklemesini iptal et',
    retry: 'Tekrar dene',
    dropHint: 'Dosyaları eklemek için buraya bırak',
    scheduledNote:
      'Zamanlanmış mesajlara henüz dosya eklenemiyor. Mesajı şimdi gönder ya da dosyaları kaldır.',
    tooLarge: '{name} 100 MB’tan büyük.',
    empty: '{name} boş.',
    tooMany: 'Bir mesajda en fazla 10 dosya olabilir.',
    nameInvalid: 'Bu dosya adı kullanılamıyor. Dosyayı yeniden adlandırıp tekrar dene.',
    rateLimited: 'Çok fazla yükleme yaptın. {seconds} saniye sonra tekrar dene.',
    quotaExceeded: 'Bu kuruluşun depolama alanı doldu.',
    quotaExceededUsage: "Depolama alanı yetmiyor: {quota}'{quotaSuffix} {used}'{usedSuffix} kullanılıyor.",
    quotaLine: "{quota}'{quotaSuffix} {used}'{usedSuffix} kullanılıyor",
    expired: 'Yükleme çok uzun sürdü ve iptal edildi. Tekrar dene.',
    rejected: 'Bu dosya güvenlik kontrolünde engellendi.',
    typeMismatch: 'Dosya, türüyle uyuşmuyor.',
    forbidden: 'Burada dosya yükleyemezsin.',
    unavailable: 'Dosyalar şu anda kullanılamıyor.',
    stillChecking: 'Güvenlik kontrolü her zamankinden uzun sürüyor.',
    uploadFailed: 'Yükleme başarısız oldu.',
    downloadFailed: 'Dosya indirilemedi.',
    downloadGone: 'Bu dosya artık yok.',
    downloadScanning: 'Bu dosya hâlâ kontrol ediliyor.',
    deleteFile: '{name} dosyasını sil',
    deleteConfirm: '{name} herkes için silinsin mi?',
    deleteYes: 'Sil',
    deleteNo: 'Vazgeç',
    deleteFailed: 'Dosya silinemedi.',
    kindDocument: 'Belge',
    kindImage: 'Görsel',
    kindSpreadsheet: 'Tablo',
    kindArchive: 'Arşiv',
    kindOther: 'Dosya',
    sizeBytes: '{value} B',
    sizeKb: '{value} KB',
    sizeMb: '{value} MB',
    sizeGb: '{value} GB',
    forwardNote: 'Ekli dosya da paylaşılacak.',
    fileOnlyMore: '{name} ve {count} dosya daha',
    longTextOffer: 'Bu mesaj 4.000 karakteri aşıyor. İstersen metni .txt dosyası olarak ekleyebilirsin.',
    longTextPlain: 'Dosya düz metin içerir: kalın, italik ve üstü çizili biçimler korunmaz.',
    longTextButton: '.txt dosyası olarak ekle',
    longTextConverted: 'Metin {name} olarak eklendi. İstersen kısa bir mesaj yazıp gönderebilirsin.',
    longTextUndo: 'Metni geri koy',
    longTextRestored: 'Metin mesaj kutusuna geri konuldu.',
    longTextDefaultName: 'Uzun mesaj',
  },
};
