import { Heading, Text } from '@react-email/components';
import { EmailLayout } from './lib/layout';
import { CallToAction } from './lib/call-to-action';

// An admin re-made a legacy Pending withdrawal as a new-style one (WithdrawalRemakeService): the card
// part now goes back to the same cards, and whatever cannot go to a card stays in the wallet. Repeated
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
}) {
  return (
    <EmailLayout
      baseUrl={baseUrl}
      userEmail={userEmail}
      supportEmail={supportEmail}
      whatsappUrl={whatsappUrl}
      telegramUrl={telegramUrl}
      subject="Your withdrawal was upgraded"
      previewText={`We've upgraded your withdrawal of SGD ${amount}.`}
    >
      <Heading>We've upgraded your withdrawal, {userName}</Heading>
      <Text>We've upgraded your withdrawal of SGD {amount}.</Text>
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
      <Text>
        <strong>SGD {remainder}</strong> is back in your wallet: add your PayNow name and mobile number to withdraw it.
      </Text>
      <CallToAction href={`${baseUrl}/withdrawals`} text="Add your PayNow details" />
      {'{{/if}}'}
      <Text>Cancelled withdrawal ID: {withdrawalId}</Text>
    </EmailLayout>
  );
}
