import { useLocale, useTranslate } from '@/shared/locale';
import { attachmentMessages } from './attachments-messages';
import { usageParts, useQuotaUsageToShow } from './quota-usage';

/**
 * "5 GB'ın 4,3 GB'ı kullanılıyor": plain text under the composer from 80 % of the file quota on, with the last usage an
 * upload start reported. Not a live region and no focus change: it is read where it is, never announced on every upload.
 */
export function QuotaLine({ orgId }: { orgId: string }) {
  const t = useTranslate(attachmentMessages);
  const locale = useLocale();
  const usage = useQuotaUsageToShow(orgId);
  if (!usage) return null;
  return <p className="bm-composer__quota ph-muted">{t('quotaLine', usageParts(usage, locale))}</p>;
}
