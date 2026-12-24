import { Text, Heading } from '@react-email/components';
import { EmailLayout } from './lib/layout';
import { BookingDetails } from './lib/booking-details';

interface BookingNotRunningEmailProps {
  baseUrl: string;
  userName: string;
  userEmail: string;
  whatsappUrl: string;
  telegramUrl: string;
  supportEmail: string;
  bookingId: string;
  direction: string;
  bookingDate: string;
  bookingTime: string;
  refundDate: string;
  refunded: string;
  boostNote: string;
}

export const BookingNotRunningEmail = ({
  baseUrl = '{{ baseUrl }}',
  userName = '{{ userName }}',
  userEmail = '{{ userEmail }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  supportEmail = '{{ supportEmail }}',
  bookingId = '{{ bookingId }}',
  direction = '{{ direction }}',
  bookingDate = '{{ bookingDate }}',
  bookingTime = '{{ bookingTime }}',
  refundDate = '{{ refundDate }}',
  refunded = '{{ refunded }}',
  boostNote = '{{ boostNote }}',
}: BookingNotRunningEmailProps) => {
  const subject = 'Train not running, booking refunded';
  const previewText = `Hi ${userName}, KTMB does not list your train. Your money is back in your wallet.`;

  return (
    <EmailLayout
      baseUrl={baseUrl}
      supportEmail={supportEmail}
      whatsappUrl={whatsappUrl}
      telegramUrl={telegramUrl}
      subject={subject}
      previewText={previewText}
      userEmail={userEmail}
      showTrustBanner={false}
    >
      <Heading
        as="h1"
        style={{
          fontSize: '28px',
          fontWeight: 'bold',
          color: '#111827',
          margin: '0 0 24px 0',
          lineHeight: '1.2',
        }}
      >
        Your booking was cancelled, {userName}
      </Heading>

      <Text style={emailStyles.message}>
        KTMB&apos;s timetable does not list this train for your date, so we cannot buy this ticket. We have cancelled
        your booking.
      </Text>

      <BookingDetails
        bookingId={bookingId}
        status="Refunded"
        direction={direction}
        bookingDate={bookingDate}
        bookingTime={bookingTime}
        refundDate={refundDate}
      />

      <Text style={emailStyles.message}>
        <strong>Your money is back</strong>
        <br />
        {refunded} is back in your BunnyBooker wallet. You do not need to do anything. {boostNote}
        <br />
        You can use it for another booking or withdraw it.
      </Text>

      <Text style={emailStyles.message}>
        <strong>Need another time?</strong>
        <br />
        <a href={`${baseUrl}/schedules`}>See the trains that run</a>
      </Text>
    </EmailLayout>
  );
};

// Preview props for development
BookingNotRunningEmail.PreviewProps = {
  baseUrl: 'https://bunnybooker.com',
  telegramUrl: 'https://t.me/bunnybooker',
  whatsappUrl: 'https://wa.me/60123456789',
  supportEmail: 'support@bunnybooker.com',
  userName: 'John Doe',
  userEmail: 'john@example.com',
  bookingId: 'BB123456789',
  direction: 'Singapore → Johor Bahru',
  bookingDate: 'Saturday, December 23, 2024',
  bookingTime: '08:30',
  refundDate: 'Friday, December 22, 2024',
  refunded: 'SGD 15.00',
  boostNote: 'This includes your boost fee of SGD 5.00.',
} as BookingNotRunningEmailProps;

export default BookingNotRunningEmail;

const emailStyles = {
  greeting: {
    fontSize: '24px',
    color: '#2c3e50',
    margin: '0 0 20px 0',
    fontWeight: '600',
  },
  message: {
    fontSize: '16px',
    lineHeight: '1.6',
    color: '#555555',
    margin: '0 0 25px 0',
  },
};
