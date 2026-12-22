import { Field, Input, makeStyles, Textarea, tokens } from '@fluentui/react-components';
import { useCidResolver } from '../../../apps/email/cidResolver';
import { RichTextEditor } from '../../../richtext/RichTextEditor';
import { RichTextView } from '../../../richtext/RichTextView';
import type { FieldProps } from './fieldProps';
import { useFieldAppearance } from './fieldAppearance';

const useStyles = makeStyles({
  rich: {
    border: `${tokens.strokeWidthThin} solid ${tokens.colorNeutralStroke2}`,
    borderRadius: tokens.borderRadiusMedium,
    padding: tokens.spacingHorizontalS,
    minWidth: 0,
  },
});

/** `string` and `memo` columns. A rich text memo is edited as such, and shown rendered when it is read-only. */
export function TextField(props: FieldProps) {
  const { attr, value, onChange, disabled, error, rows, context } = props;
  const appearance = useFieldAppearance(disabled);
  const text = typeof value === 'string' ? value : '';
  const rich = attr.kind === 'memo' && attr.format === 'RichText';
  const readOnly = props.readOnly ?? disabled;
  return (
    <Field label={attr.displayName} required={attr.required} validationMessage={error}>
      {rich && readOnly ? (
        <RichTextValue label={attr.displayName} value={text} emailId={context.table === 'email' ? context.record?.id : undefined} />
      ) : rich ? (
        <RichTextEditor ariaLabel={attr.displayName} value={text} disabled={disabled} onChange={onChange} onDirty={props.onDirty} />
      ) : attr.kind === 'memo' ? (
        <Textarea appearance={appearance} resize="vertical" rows={rows} value={text} disabled={disabled} maxLength={attr.maxLength} onChange={(_, d) => onChange(d.value)} />
      ) : (
        <Input appearance={appearance} value={text} disabled={disabled} maxLength={attr.maxLength} onChange={(_, d) => onChange(d.value)} />
      )}
    </Field>
  );
}

/** The rendered value; on a saved email its `cid:` images come from the attachments. */
function RichTextValue({ label, value, emailId }: { label: string; value: string; emailId: string | undefined }) {
  const styles = useStyles();
  const resolveCid = useCidResolver(emailId);
  return (
    <div role="group" aria-label={label} className={styles.rich}>
      <RichTextView value={value} resolveCid={resolveCid} />
    </div>
  );
}
