import { Heading, Section, Row, Column, Text } from '@react-email/components';
import { EmailLayout } from './lib/layout';

// One receipt-style summary for every completed withdrawal: card refunds and
// PayNow payouts are listed line by line (the legacy single-PayNow email
// passes one PayNow line), then the amount table. It mirrors the attached
// PDF payout receipt. Repeated rows use Handlebars {{#each}}; every {{ value }}
// is HTML-escaped by the engine, so user-controlled text (payee name, card
// brand) cannot inject markup. Display strings are composed and masked in C#
// (WithdrawalCompletedEmailModel): payee "Jane A. T.", phone "•••• 4567".

const ink = '#111827';
const muted = '#6b7280';
const line = '#e5e7eb';
const brandSoft = '#fff4ed';

const label: React.CSSProperties = {
  margin: '0',
  fontSize: '12px',
  fontWeight: 600,
  letterSpacing: '0.06em',
  textTransform: 'uppercase',
  color: muted,
};
const cellText: React.CSSProperties = { margin: '0', fontSize: '15px', lineHeight: '22px', color: ink };
const small: React.CSSProperties = { margin: '2px 0 0 0', fontSize: '13px', lineHeight: '19px', color: muted };
const amountCell: React.CSSProperties = {
  ...cellText,
  textAlign: 'right',
  whiteSpace: 'nowrap',
  fontVariantNumeric: 'tabular-nums',
};

export default function WithdrawalCompleted({
  baseUrl = '{{ baseUrl }}',
  userName = '{{ userName }}',
  userEmail = '{{ userEmail }}',
  supportEmail = '{{ supportEmail }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  feeLabel = '{{ feeLabel }}',
  feeLine = '{{ feeLine }}',
  receiptsNote = '{{ receiptsNote }}',
  receiptPdfNote = '{{ receiptPdfNote }}',
  date = '{{ date }}',
  withdrawalId = '{{ withdrawalId }}',
  total = '{{ total }}',
  gross = '{{ gross }}',
}) {
  return (
    <EmailLayout
      baseUrl={baseUrl}
      userEmail={userEmail}
      supportEmail={supportEmail}
      whatsappUrl={whatsappUrl}
      telegramUrl={telegramUrl}
      showTrustBanner={false}
      subject="Withdrawal completed"
      previewText={`Your withdrawal is complete: SGD ${total} paid out.`}
    >
      {'{{#if feeOnly}}'}
      <Heading as="h2" style={{ margin: '0 0 8px 0', fontSize: '24px', color: ink }}>
        Your withdrawal is complete
      </Heading>
      <Text style={{ margin: '0 0 24px 0', color: ink }}>
        Hi {userName}, the whole amount was covered by the withdrawal fee, so nothing was paid out.
      </Text>
      {'{{else}}'}
      <Heading as="h2" style={{ margin: '0 0 8px 0', fontSize: '24px', color: ink }}>
        Your withdrawal is paid
      </Heading>
      <Text style={{ margin: '0 0 24px 0', color: ink }}>
        Hi {userName}, we have sent your money. Here is your payout summary.
      </Text>
      {'{{/if}}'}

      <Section style={{ border: `1px solid ${line}`, borderRadius: '12px', overflow: 'hidden' }}>
        {/* headline amount */}
        <Section style={{ backgroundColor: brandSoft, padding: '20px 20px 18px 20px' }}>
          <Row>
            <Column>
              <Text style={{ ...small, margin: '0' }}>Amount paid out</Text>
              <Text style={{ margin: '2px 0 0 0', fontSize: '30px', lineHeight: '36px', fontWeight: 700, color: ink }}>
                <span style={{ fontSize: '16px', color: muted, fontWeight: 700 }}>SGD</span> {total}
              </Text>
              <Text style={small}>
                {'{{#if feeOnly}}'}Completed on{'{{else}}'}Paid on{'{{/if}}'} {date}
              </Text>
            </Column>
            <Column align="right" style={{ verticalAlign: 'top', width: '90px' }}>
              <span
                style={{
                  display: 'inline-block',
                  padding: '4px 12px',
                  borderRadius: '999px',
                  backgroundColor: '#d1fae5',
                  color: '#047857',
                  fontSize: '13px',
                  fontWeight: 700,
                  letterSpacing: '0.05em',
                }}
              >
                {'{{#if feeOnly}}'}DONE{'{{else}}'}PAID{'{{/if}}'}
              </span>
            </Column>
          </Row>
        </Section>

        {/* where the money went */}
        <Section style={{ padding: '18px 20px 4px 20px' }}>
          {'{{#if hasLines}}'}
          <Text style={{ ...label, marginBottom: '10px' }}>Paid to</Text>
          {'{{/if}}'}
          {'{{#each cardLegs}}'}
          <Row style={{ borderBottom: `1px solid ${line}` }}>
            <Column style={{ padding: '10px 0', verticalAlign: 'top' }}>
              <Text style={{ ...cellText, fontWeight: 600 }}>Card refund · {'{{ label }}'}</Text>
              <Text style={small}>{'{{ statementNote }}'}</Text>
              {'{{#if arn}}'}
              <Text style={small}>Bank reference (ARN): {'{{ arn }}'}</Text>
              {'{{/if}}'}
            </Column>
            <Column style={{ padding: '10px 0 10px 12px', verticalAlign: 'top', width: '120px' }}>
              <Text style={amountCell}>SGD {'{{ amount }}'}</Text>
            </Column>
          </Row>
          {'{{/each}}'}
          {'{{#each payNowLegs}}'}
          <Row style={{ borderBottom: `1px solid ${line}` }}>
            <Column style={{ padding: '10px 0', verticalAlign: 'top' }}>
              <Text style={{ ...cellText, fontWeight: 600 }}>PayNow · {'{{ payee }}'}</Text>
              <Text style={small}>Mobile ending {'{{ phone }}'}</Text>
            </Column>
            <Column style={{ padding: '10px 0 10px 12px', verticalAlign: 'top', width: '120px' }}>
              <Text style={amountCell}>SGD {'{{ amount }}'}</Text>
            </Column>
          </Row>
          {'{{/each}}'}
        </Section>

        {/* amount table */}
        <Section style={{ padding: '8px 20px 16px 20px' }}>
          <Row>
            <Column style={{ padding: '6px 0' }}>
              <Text style={{ ...cellText, color: muted }}>Amount withdrawn</Text>
            </Column>
            <Column style={{ padding: '6px 0', width: '120px' }}>
              <Text style={{ ...amountCell, color: muted }}>SGD {gross}</Text>
            </Column>
          </Row>
          <Row>
            <Column style={{ padding: '6px 0' }}>
              <Text style={{ ...cellText, color: muted }}>{feeLabel}</Text>
            </Column>
            <Column style={{ padding: '6px 0', width: '120px' }}>
              <Text style={{ ...amountCell, color: muted }}>{feeLine}</Text>
            </Column>
          </Row>
          <Row style={{ borderTop: `1px solid ${ink}` }}>
            <Column style={{ padding: '10px 0 0 0' }}>
              <Text style={{ ...cellText, fontWeight: 700 }}>Total paid out</Text>
            </Column>
            <Column style={{ padding: '10px 0 0 0', width: '120px' }}>
              <Text style={{ ...amountCell, fontWeight: 700 }}>SGD {total}</Text>
            </Column>
          </Row>
        </Section>

        {/* reference */}
        <Section style={{ backgroundColor: '#f9fafb', borderTop: `1px solid ${line}`, padding: '12px 20px' }}>
          <Text style={{ ...small, margin: '0' }}>
            Withdrawal ID{' '}
            <span style={{ color: ink, fontFamily: 'ui-monospace, Menlo, Consolas, monospace' }}>{withdrawalId}</span>
          </Text>
        </Section>
      </Section>

      {'{{#if hasReceipts}}'}
      <Text style={{ margin: '20px 0 0 0', color: ink }}>{receiptsNote}</Text>
      {'{{/if}}'}
      {'{{#if hasReceiptPdf}}'}
      <Text style={{ margin: '20px 0 0 0', color: ink }}>{receiptPdfNote}</Text>
      {'{{/if}}'}
      <Text style={{ ...small, margin: '12px 0 0 0' }}>
        Questions? Email {supportEmail} and quote your withdrawal ID.
      </Text>
    </EmailLayout>
  );
}
