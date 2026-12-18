import { Heading, Text } from '@react-email/components';
import { EmailLayout } from './lib/layout';
import { CallToAction } from './lib/call-to-action';

// Contract v2.0 (single-source withdrawals): a card refund definitively failed.
// The money of that card leg is back in the wallet and can now only be
// withdrawn by PayNow (it shows under the PayNow source).
export default function WithdrawalCardRefundFailed({
  baseUrl = '{{ baseUrl }}',
  userName = '{{ userName }}',
  userEmail = '{{ userEmail }}',
  supportEmail = '{{ supportEmail }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  amount = '{{ amount }}',
  returnedAmount = '{{ returnedAmount }}',
  cardLabel = '{{ cardLabel }}',
  withdrawalId = '{{ withdrawalId }}',
}) {
  return (
    <EmailLayout
      baseUrl={baseUrl}
      userEmail={userEmail}
      supportEmail={supportEmail}
      whatsappUrl={whatsappUrl}
      telegramUrl={telegramUrl}
      subject="Your card refund could not go through"
      previewText="The money is back in your wallet. You can withdraw it by PayNow."
    >
      <Heading>Your card refund could not go through, {userName}</Heading>
      <Text>
        We could not refund SGD {returnedAmount} to your {cardLabel} for your withdrawal of SGD {amount}. Your money is
        safe: the SGD {returnedAmount} is back in your BunnyBooker wallet.
      </Text>
      <Text>
        This money can no longer go back to that card. To get it out, open Withdraw in the app and choose PayNow. You
        will need your PayNow full name (as registered) and mobile number.
      </Text>
      <CallToAction href={`${baseUrl}/withdrawals`} text="Withdraw by PayNow" />
      <Text>Withdrawal ID: {withdrawalId}</Text>
    </EmailLayout>
  );
}
