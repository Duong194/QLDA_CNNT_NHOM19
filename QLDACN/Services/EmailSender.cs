using System.Net;
using System.Net.Mail;

namespace QLDACN.Services
{
    public interface IEmailSender
    {
        Task SendEmailAsync(string email, string subject, string message);
    }

    public class EmailSender : IEmailSender
    {
        private readonly IConfiguration _configuration;

        public EmailSender(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public async Task SendEmailAsync(string email, string subject, string message)
        {
            var mail = _configuration["EmailSettings:Mail"];
            var pw = _configuration["EmailSettings:Password"];
            var host = _configuration["EmailSettings:Host"] ?? "smtp.gmail.com";
            var port = int.Parse(_configuration["EmailSettings:Port"] ?? "587");

            // Kiểm tra xem đã cấu hình email chưa
            if (string.IsNullOrEmpty(mail) || string.IsNullOrEmpty(pw) || 
                mail == "your-email@gmail.com" || pw == "your-app-password")
            {
                Console.WriteLine("['EmailSender'] Cảnh báo: Chưa cấu hình EmailSettings trong appsettings.json. Vui lòng cập nhật email thật để gửi thư.");
                return;
            }

            using var client = new SmtpClient(host, port)
            {
                EnableSsl = true,
                UseDefaultCredentials = false,
                Credentials = new NetworkCredential(mail, pw),
                DeliveryMethod = SmtpDeliveryMethod.Network
            };

            var mailMessage = new MailMessage(from: mail, to: email, subject, message)
            {
                IsBodyHtml = true
            };

            await client.SendMailAsync(mailMessage);
        }
    }
}
