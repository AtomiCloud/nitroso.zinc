import { Heading, Text } from '@react-email/components';
import { EmailLayout } from './lib/layout';
import { CallToAction } from './lib/call-to-action';

// An admin re-made a legacy Pending withdrawal as a new-style one (WithdrawalRemakeService): the card
// part now goes back to the same cards, and whatever cannot go to a card stays in the wallet. When nothing
// could go to a card (walletOnly) there is no new withdrawal: the old one is cancelled and the money is back
// in the wallet, and the email says so instead of "upgraded". The title and first line come from C#
// (RemadeEmailModel) so the subject, the page title and the preview cannot drift apart. Repeated
// rows use Handlebars {{#each}}; every {{ value }} is HTML-escaped by the engine. Display strings
// (amounts, "Visa •••• 4242") are composed in C# (RemadeEmailModel).
export default function WithdrawalRemade({
  baseUrl = '{{ baseUrl }}',
  userName = '{{ userName }}',
  userEmail = '{{ userEmail }}',
  supportEmail = '{{ supportEmail }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  amount = '{{ amount }}',
  fee = '{{ fee }}',
  remainder = '{{ remainder }}',
  refundTime = '{{ refundTime }}',
  withdrawalId = '{{ withdrawalId }}',
  newWithdrawalId = '{{ newWithdrawalId }}',
  title = '{{ title }}',
  firstLine = '{{ firstLine }}',
}) {
  return (
    <EmailLayout
      baseUrl={baseUrl}
      userEmail={userEmail}
      supportEmail={supportEmail}
      whatsappUrl={whatsappUrl}
      telegramUrl={telegramUrl}
      subject={title}
      previewText={firstLine}
    >
      <Heading>
        {'{{#if walletOnly}}'}We cancelled your withdrawal, {userName}
        {'{{else}}'}We've upgraded your withdrawal, {userName}
        {'{{/if}}'}
      </Heading>
      <Text>{firstLine}</Text>
      {'{{#if hasCardLegs}}'}
      <Text>You do not need to do anything for the card part.</Text>
      {'{{#each cardLegs}}'}
      <Text style={{ margin: '0 0 8px 0' }}>
        <strong>SGD {'{{ net }}'}</strong> goes back to {'{{ label }}'}.{'{{#if hasFee}}'} (SGD {'{{ gross }}'} less a
        SGD {'{{ fee }}'} withdrawal fee){'{{/if}}'}
      </Text>
      {'{{/each}}'}
      {'{{#if hasFee}}'}
      <Text>Withdrawal fee in total: SGD {fee}.</Text>
      {'{{/if}}'}
      <Text>{refundTime}</Text>
      {'{{/if}}'}
      {'{{#if hasRemainder}}'}
      {'{{#if walletOnly}}'}
      <Text>Add your PayNow name and mobile number, then request a withdrawal again.</Text>
      {'{{else}}'}
      <Text>
        <strong>SGD {remainder}</strong> is back in your wallet: add your PayNow name and mobile number to withdraw it.
      </Text>
      {'{{/if}}'}
      <CallToAction href={`${baseUrl}/withdrawals`} text="Add your PayNow details" />
      {'{{/if}}'}
      {'{{#unless walletOnly}}'}
      <Text>New withdrawal ID: {newWithdrawalId}</Text>
      {'{{/unless}}'}
      <Text>Cancelled withdrawal ID: {withdrawalId}</Text>
    </EmailLayout>
  );
}
