import { Heading, Text } from '@react-email/components';
import { EmailLayout } from './lib/layout';

// Two renderings in one template, switched by `hasLegs`:
//  - leg-by-leg (pieces flow): one line per completed card leg + a PayNow line
//  - legacy single-method (PayNow only): the original layout
// Repeated rows use Handlebars {{#each}}; every {{ value }} is HTML-escaped by
// the engine, so user-controlled text (payee name, card brand) cannot inject
// markup. The sentences are composed in C# (WithdrawalCompletedEmailModel).
export default function WithdrawalCompleted({
  baseUrl = '{{ baseUrl }}',
  userName = '{{ userName }}',
  userEmail = '{{ userEmail }}',
  supportEmail = '{{ supportEmail }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  amount = '{{ amount }}',
  fee = '{{ fee }}',
  net = '{{ net }}',
  payeeName = '{{ payeeName }}',
  payNowNumber = '{{ payNowNumber }}',
  reference = '{{ reference }}',
  remarks = '{{ remarks }}',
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
      subject="Withdrawal completed"
      previewText="Your withdrawal is complete."
    >
      {'{{#if hasLegs}}'}
      {'{{#if feeOnly}}'}
      <Heading>Your withdrawal is complete, {userName}</Heading>
      <Text>The whole amount was covered by the withdrawal fee, so nothing was paid out.</Text>
      {'{{else}}'}
      <Heading>Your withdrawal is paid, {userName}</Heading>
      {'{{/if}}'}
      {'{{#if hasCardLegs}}'}
      <Text>Refunded to your card(s):</Text>
      {'{{#each cardLegs}}'}
      <Text style={{ margin: '0 0 12px 0' }}>
        {'{{ label }}'} — SGD {'{{ amount }}'}
        <br />
        <span style={{ color: '#6b7280', fontSize: '14px' }}>{'{{ statementNote }}'}</span>
      </Text>
      {'{{/each}}'}
      {'{{/if}}'}
      {'{{#each payNowLegs}}'}
      <Text style={{ margin: '0 0 12px 0' }}>
        PayNow to {'{{ payee }}'}, {'{{ phone }}'} — SGD {'{{ amount }}'}
      </Text>
      {'{{/each}}'}
      <Text>
        Withdrawn: SGD {gross}
        <br />
        Fee: SGD {fee}
        <br />
        <strong>Total paid: SGD {total}</strong>
      </Text>
      <Text>
        Completed at: {date}
        <br />
        Withdrawal ID: {withdrawalId}
      </Text>
      {'{{#if hasReceipts}}'}
      <Text>Your PayNow payout receipt PDF(s) are attached. Keep it for your records.</Text>
      {'{{/if}}'}
      {'{{else}}'}
      <Heading>Your withdrawal is paid, {userName}</Heading>
      <Text>
        SGD {net} has been paid to {payeeName} via PayNow ({payNowNumber}).
      </Text>
      <Text>
        Withdrawal: SGD {amount}
        <br />
        Fee: SGD {fee}
        <br />
        <strong>Amount paid: SGD {net}</strong>
      </Text>
      <Text>
        Paid at: {date}
        <br />
        Reference: {reference}
        <br />
        Remarks: {remarks}
        <br />
        Withdrawal ID: {withdrawalId}
      </Text>
      <Text>Your payout receipt PDF is attached. Keep it for your records.</Text>
      {'{{/if}}'}
    </EmailLayout>
  );
}
