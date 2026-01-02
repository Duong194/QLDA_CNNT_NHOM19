using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QLDACN.Data;
using QLDACN.Models;
using System.Security.Claims;

using QLDACN.Models.ViewModels;
using QLDACN.Services;

namespace QLDACN.Controllers
{
    [Authorize(Roles = "Staff,Admin")]
    public class StaffController : Controller
    {
        private readonly RecyclingDbContext _db;
        private readonly IEmailSender _emailSender;

        private readonly ILogger<StaffController> _logger;

        public StaffController(RecyclingDbContext db, IEmailSender emailSender, ILogger<StaffController> logger) 
        { 
            _db = db; 
            _emailSender = emailSender;
            _logger = logger;
        }

        public async Task<IActionResult> Index()
        {
            var viewModel = new StaffDashboardViewModel();

            viewModel.TotalReceipts = await _db.WasteReceipts.CountAsync();
            viewModel.TotalRedemptions = await _db.GiftRedemptions.CountAsync();

            viewModel.ApprovedSchedules = await _db.PickupSchedules.CountAsync(s => s.Status == "Approved");
            viewModel.PendingSchedules = await _db.PickupSchedules.CountAsync(s => s.Status == "Pending");

            viewModel.CompletedRedemptions = await _db.GiftRedemptions.CountAsync(r => r.Status == "Completed");
            viewModel.PendingRedemptions = await _db.GiftRedemptions.CountAsync(r => r.Status == "Pending");


            viewModel.TotalUsers = await _db.Users.CountAsync(u => u.Role != null && u.Role.RoleName == "User");

            // User Growth (Last 6 months)
            var today = DateTime.UtcNow;
            var sixMonthsAgo = new DateTime(today.Year, today.Month, 1).AddMonths(-5);
            
            // Fetch relevant users into memory to group by date parts reliably
            var recentUsers = await _db.Users
                .Where(u => u.CreatedAt >= sixMonthsAgo && u.Role != null && u.Role.RoleName == "User")
                .Select(u => u.CreatedAt)
                .ToListAsync();

            var groupedUsers = recentUsers
                .GroupBy(d => new { d.Year, d.Month })
                .Select(g => new
                {
                    Label = $"{g.Key.Month}/{g.Key.Year}",
                    Count = g.Count(),
                    Year = g.Key.Year,
                    Month = g.Key.Month
                })
                .OrderBy(x => x.Year).ThenBy(x => x.Month)
                .ToList();

            // Fill in missing months if needed, or just show what we have
            viewModel.UserGrowthLabels = groupedUsers.Select(x => x.Label).ToList();
            viewModel.UserGrowthData = groupedUsers.Select(x => x.Count).ToList();

            // Top 5 Redeemed Gifts
            viewModel.TopGifts = await _db.RedemptionDetails
                .Include(d => d.Gift)
                .GroupBy(d => d.Gift.Name)
                .Select(g => new TopGiftViewModel
                {
                    GiftName = g.Key ?? "Unknown",
                    TotalRedeemed = g.Sum(d => d.Quantity)
                })
                .OrderByDescending(g => g.TotalRedeemed)
                .Take(5)
                .ToListAsync();

            // Top 5 Recorded Waste Types
            viewModel.TopWasteTypes = await _db.ReceiptDetails
                .Include(d => d.WasteType)
                .GroupBy(d => new { d.WasteType.Name, d.WasteType.Unit })
                .Select(g => new TopWasteTypeViewModel
                {
                    WasteTypeName = g.Key.Name ?? "Unknown",
                    Unit = g.Key.Unit ?? "",
                    TotalQuantity = g.Sum(d => d.QuantityOfWaste)
                })
                .OrderByDescending(g => g.TotalQuantity)
                .Take(5)
                .ToListAsync();

            return View(viewModel);
        }

        public async Task<IActionResult> Schedules(string? status)
        {
            var query = _db.PickupSchedules
                .Include(s => s.User)
                .Include(s => s.WasteReceipts)
                .OrderByDescending(s => s.ScheduledDate)
                .AsQueryable();
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (status.Equals("pending", StringComparison.OrdinalIgnoreCase))
                    query = query.Where(s => s.Status == "Pending");
                else if (status.Equals("approved", StringComparison.OrdinalIgnoreCase))
                    query = query.Where(s => s.Status == "Approved");
            }
            var list = await query.ToListAsync();
            ViewData["StatusFilter"] = string.IsNullOrWhiteSpace(status) ? "all" : status.ToLower();
            return View(list);
        }

        public async Task<IActionResult> Receipts()
        {
            var receipts = await _db.WasteReceipts
                .Include(r => r.Schedule)!.ThenInclude(s => s!.User)
                .Include(r => r.Details)!.ThenInclude(d => d.WasteType)
                .OrderByDescending(r => r.CreatedAt)
                .ToListAsync();
            return View(receipts);
        }

        public async Task<IActionResult> Deliveries()
        {
            var deliveries = await _db.GiftRedemptions
                .Include(d => d.User)
                .Include(d => d.Staff)
                .OrderByDescending(d => d.CreatedAt)
                .ToListAsync();
            return View(deliveries);
        }

        [HttpGet]
        public async Task<IActionResult> RedemptionDetails(int id)
        {
            var redemption = await _db.GiftRedemptions
                .Include(r => r.User)
                .Include(r => r.Staff)
                .Include(r => r.Details)!.ThenInclude(d => d.Gift)
                .FirstOrDefaultAsync(r => r.RedemptionId == id);
            if (redemption == null) return NotFound();
            return View(redemption);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ApproveDelivery(int id)
        {
            var redemption = await _db.GiftRedemptions
                .Include(r => r.User)
                .Include(r => r.Staff)
                .Include(r => r.Details)!.ThenInclude(d => d.Gift)
                .FirstOrDefaultAsync(r => r.RedemptionId == id);
            if (redemption == null) return NotFound();
            if (redemption.Status != "Completed")
            {
                if (int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var staffId))
                {
                    redemption.StaffId = staffId;
                }
                redemption.Status = "Completed";
                redemption.UpdatedAt = DateTime.UtcNow;

                // Khấu trừ điểm nếu chưa khấu trừ cho đơn này
                if (redemption.UserId > 0)
                {
                    var alreadyRedeemedTx = await _db.PointTransactions.AnyAsync(p =>
                        p.UserId == redemption.UserId &&
                        p.TransactionType == "Redeem" &&
                        p.ReferenceType == "GiftRedemption" &&
                        p.ReferenceId == redemption.RedemptionId);

                    if (!alreadyRedeemedTx)
                    {
                        _db.PointTransactions.Add(new PointTransaction
                        {
                            UserId = redemption.UserId,
                            TransactionType = "Redeem",
                            Points = redemption.TotalPointsSpent,
                            ReferenceId = redemption.RedemptionId,
                            ReferenceType = "GiftRedemption",
                            Description = "Đổi quà - duyệt bởi nhân viên",
                            CreatedAt = DateTime.UtcNow
                        });

                        // Sử dụng redemption.User đã được Include ở trên, không cần query lại
                        if (redemption.User != null)
                        {
                            redemption.User.TotalPoints -= redemption.TotalPointsSpent;
                        }
                    }
                }
                await _db.SaveChangesAsync();

                // Send Email Notification
                if (redemption.User != null && !string.IsNullOrEmpty(redemption.User.Email))
                {
                    try
                    {
                        _logger.LogInformation("Sending approval email to User {UserId} at {Email}", redemption.UserId, redemption.User.Email);
                        
                        var subject = $"[Trash to Reward] Đơn quà #{redemption.RedemptionId} đã được duyệt và sắp giao đến bạn";
                        
                        // Tạo danh sách HTML cho từng món quà
                        var giftItemsHtml = "";
                        foreach (var item in redemption.Details)
                        {
                            var giftName = item.Gift?.Name ?? "Quà tặng";
                            var giftImage = item.Gift?.ImageUrl ?? "https://via.placeholder.com/100";
                            var quantity = item.Quantity;
                            var points = item.TotalPoints;
                            
                            giftItemsHtml += $@"
                                <div style='display: flex; align-items: center; padding: 10px; border-bottom: 1px solid #eee;'>
                                    <img src='{giftImage}' alt='{giftName}' style='width: 60px; height: 60px; object-fit: cover; border-radius: 8px; margin-right: 15px;'>
                                    <div>
                                        <p style='margin: 0; font-weight: bold; color: #333;'>{giftName}</p>
                                        <p style='margin: 5px 0 0; font-size: 13px; color: #666;'>Số lượng: {quantity} | Điểm: {points:N0}</p>
                                    </div>
                                </div>";
                        }

                        var message = $@"
                            <div style='font-family: Arial, sans-serif; max-width: 600px; margin: 0 auto; padding: 20px; background-color: #ffffff; border-radius: 16px; border: 1px solid #e0e0e0; box-shadow: 0 4px 12px rgba(0,0,0,0.05);'>
                                <div style='text-align: center; margin-bottom: 20px;'>
                                    <h2 style='color: #00A67E; margin: 0; font-size: 24px;'>Đơn Đổi Quà Đã Được Duyệt!</h2>
                                    <p style='color: #666; font-size: 14px; margin-top: 5px;'>Cảm ơn bạn đã chung tay bảo vệ môi trường</p>
                                </div>
                                
                                <div style='background-color: #f8f9fa; padding: 15px; border-radius: 12px; margin-bottom: 20px;'>
                                    <p style='margin: 0 0 10px; color: #333;'>Xin chào <strong>{redemption.User.FullName ?? redemption.User.Username}</strong>,</p>
                                    <p style='margin: 0; color: #555; line-height: 1.5;'>
                                        Tin vui! Đơn đổi quà của bạn (<strong>#{redemption.RedemptionId}</strong>) đã được nhân viên duyệt thành công và đang được chuẩn bị để giao đến bạn.
                                    </p>
                                </div>

                                <h3 style='color: #333; font-size: 16px; border-bottom: 2px solid #00A67E; padding-bottom: 8px; margin-bottom: 15px;'>Chi tiết phần quà</h3>
                                <div style='margin-bottom: 25px;'>
                                    {giftItemsHtml}
                                </div>

                                <div style='background-color: #f0fdf4; border: 1px solid #bbf7d0; padding: 15px; border-radius: 12px;'>
                                    <h4 style='margin: 0 0 10px; color: #166534; font-size: 14px;'>Thông tin nhận hàng</h4>
                                    <p style='margin: 5px 0; font-size: 13px; color: #14532d;'><strong>📍 Địa chỉ:</strong> {redemption.DeliveryAddress}</p>
                                    <p style='margin: 5px 0; font-size: 13px; color: #14532d;'><strong>⏰ Thời gian duyệt:</strong> {DateTime.UtcNow.AddHours(7):dd/MM/yyyy HH:mm}</p>
                                    <p style='margin: 5px 0; font-size: 13px; color: #14532d;'><strong>📦 Trạng thái:</strong> Đang giao hàng</p>
                                </div>

                                <div style='text-align: center; margin-top: 30px; border-top: 1px solid #eee; padding-top: 20px;'>
                                    <p style='font-size: 12px; color: #999; margin: 0;'>Trash to Reward - Biến rác thải thành quà tặng</p>
                                    <p style='font-size: 12px; color: #999; margin: 5px 0 0;'>Đây là email tự động, vui lòng không trả lời.</p>
                                </div>
                            </div>
                        ";
                        await _emailSender.SendEmailAsync(redemption.User.Email, subject, message);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error sending email for redemption {Id}", id);
                        // Ignore email errors to ensure transaction success
                    }
                }
            }
            return RedirectToAction(nameof(Deliveries));
        }

        // --- Quản lý Phần quà (Gifts) ---

        public async Task<IActionResult> Gifts()
        {
            var gifts = await _db.Gifts.OrderByDescending(g => g.CreatedAt).ToListAsync();
            return View(gifts);
        }

        public IActionResult CreateGift()
        {
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateGift(Gift gift)
        {
            if (ModelState.IsValid)
            {
                gift.CreatedAt = DateTime.UtcNow;
                gift.Status = "Active"; // Mặc định Active
                _db.Gifts.Add(gift);
                await _db.SaveChangesAsync();
                return RedirectToAction(nameof(Gifts));
            }
            return View(gift);
        }

        public async Task<IActionResult> EditGift(int id)
        {
            var gift = await _db.Gifts.FindAsync(id);
            if (gift == null) return NotFound();
            return View(gift);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> EditGift(int id, Gift gift)
        {
            if (id != gift.GiftId) return NotFound();

            if (ModelState.IsValid)
            {
                try
                {
                    var existingGift = await _db.Gifts.FindAsync(id);
                    if (existingGift == null) return NotFound();

                    existingGift.Name = gift.Name;
                    existingGift.Description = gift.Description;
                    existingGift.ImageUrl = gift.ImageUrl;
                    existingGift.PointsRequired = gift.PointsRequired;
                    existingGift.StockQuantity = gift.StockQuantity;
                    existingGift.Category = gift.Category;
                    existingGift.Status = gift.Status;
                    existingGift.UpdatedAt = DateTime.UtcNow;

                    _db.Update(existingGift);
                    await _db.SaveChangesAsync();
                }
                catch (DbUpdateConcurrencyException)
                {
                    if (!_db.Gifts.Any(e => e.GiftId == id)) return NotFound();
                    else throw;
                }
                return RedirectToAction(nameof(Gifts));
            }
            return View(gift);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteGift(int id)
        {
            var gift = await _db.Gifts.FindAsync(id);
            if (gift != null)
            {
                _db.Gifts.Remove(gift);
                await _db.SaveChangesAsync();
            }
            return RedirectToAction(nameof(Gifts));
        }

        // --- Quản lý Loại vật liệu (WasteTypes) ---

        public async Task<IActionResult> WasteTypes()
        {
            var wasteTypes = await _db.WasteTypes.OrderBy(w => w.Name).ToListAsync();
            return View(wasteTypes);
        }

        public IActionResult CreateWasteType()
        {
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateWasteType(WasteType wasteType)
        {
            if (ModelState.IsValid)
            {
                wasteType.CreatedAt = DateTime.UtcNow;
                wasteType.Status = "Active";
                _db.WasteTypes.Add(wasteType);
                await _db.SaveChangesAsync();
                return RedirectToAction(nameof(WasteTypes));
            }
            return View(wasteType);
        }

        public async Task<IActionResult> EditWasteType(int id)
        {
            var wasteType = await _db.WasteTypes.FindAsync(id);
            if (wasteType == null) return NotFound();
            return View(wasteType);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> EditWasteType(int id, WasteType wasteType)
        {
            if (id != wasteType.WasteTypeId) return NotFound();

            if (ModelState.IsValid)
            {
                try
                {
                    var existing = await _db.WasteTypes.FindAsync(id);
                    if (existing == null) return NotFound();

                    existing.Name = wasteType.Name;
                    existing.Category = wasteType.Category;
                    existing.Description = wasteType.Description;
                    existing.PointPerUnit = wasteType.PointPerUnit;
                    existing.Unit = wasteType.Unit;
                    existing.Status = wasteType.Status;
                    existing.UpdatedAt = DateTime.UtcNow;

                    _db.Update(existing);
                    await _db.SaveChangesAsync();
                }
                catch (DbUpdateConcurrencyException)
                {
                    if (!_db.WasteTypes.Any(e => e.WasteTypeId == id)) return NotFound();
                    else throw;
                }
                return RedirectToAction(nameof(WasteTypes));
            }
            return View(wasteType);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteWasteType(int id)
        {
            var wasteType = await _db.WasteTypes.FindAsync(id);
            if (wasteType != null)
            {
                _db.WasteTypes.Remove(wasteType);
                await _db.SaveChangesAsync();
            }
            return RedirectToAction(nameof(WasteTypes));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ApproveSchedule(int id)
        {
            var schedule = await _db.PickupSchedules.FirstOrDefaultAsync(s => s.ScheduledId == id);
            if (schedule == null) return NotFound();
            if (schedule.Status != "Approved")
            {
                schedule.Status = "Approved";
                schedule.UpdateAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
            }
            return RedirectToAction(nameof(Schedules));
        }

        [HttpGet]
        public async Task<IActionResult> CreateReceipt(int id)
        {
            var schedule = await _db.PickupSchedules
                .Include(s => s.User)
                .FirstOrDefaultAsync(s => s.ScheduledId == id);
            if (schedule == null) return NotFound();
            var wasteTypes = await _db.WasteTypes
                .Where(w => w.Status == "Active")
                .OrderBy(w => w.Name)
                .ToListAsync();
            ViewBag.Schedule = schedule;
            ViewBag.WasteTypes = wasteTypes;
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateReceipt(int scheduleId, int[] wasteTypeIds, decimal[] quantities, string? note)
        {
            if (wasteTypeIds == null || quantities == null || wasteTypeIds.Length == 0 || wasteTypeIds.Length != quantities.Length)
                return BadRequest("Dữ liệu không hợp lệ");
            var schedule = await _db.PickupSchedules
                .Include(s => s.User)
                .FirstOrDefaultAsync(s => s.ScheduledId == scheduleId);
            if (schedule == null) return NotFound();

            var wtIds = wasteTypeIds.Distinct().ToArray();
            var wasteTypes = await _db.WasteTypes
                .Where(w => wtIds.Contains(w.WasteTypeId))
                .ToDictionaryAsync(w => w.WasteTypeId);

            decimal totalPoints = 0m;
            for (int i = 0; i < wasteTypeIds.Length; i++)
            {
                var wtId = wasteTypeIds[i];
                var qty = quantities[i];
                if (!wasteTypes.TryGetValue(wtId, out var wt)) return BadRequest("Loại rác không hợp lệ");
                if (qty <= 0) return BadRequest("Số lượng phải lớn hơn 0");
                totalPoints += wt.PointPerUnit * qty;
            }

            var receipt = new WasteReceipt
            {
                ScheduledId = schedule.ScheduledId,
                TotalPoints = totalPoints,
                Note = note,
                CreatedAt = DateTime.UtcNow
            };
            _db.WasteReceipts.Add(receipt);
            await _db.SaveChangesAsync();

            for (int i = 0; i < wasteTypeIds.Length; i++)
            {
                var wtId = wasteTypeIds[i];
                var qty = quantities[i];
                var wt = wasteTypes[wtId];
                _db.ReceiptDetails.Add(new ReceiptDetail
                {
                    ReceiptId = receipt.ReceiptId,
                    WasteTypeId = wt.WasteTypeId,
                    QuantityOfWaste = qty,
                    PointsPerUnit = wt.PointPerUnit,
                    TotalWastePoints = wt.PointPerUnit * qty
                });
            }

            _db.PointTransactions.Add(new PointTransaction
            {
                UserId = schedule.UserId,
                TransactionType = "Issue",
                Points = totalPoints,
                ReferenceId = receipt.ReceiptId,
                ReferenceType = "WasteReceipt",
                Description = $"Ghi nhận rác từ lịch #{schedule.ScheduledId}",
                CreatedAt = DateTime.UtcNow
            });

            if (schedule.User != null)
            {
                schedule.User.TotalPoints += totalPoints;
            }
            schedule.StaffId = int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var staffId) ? staffId : schedule.StaffId;
            schedule.UpdateAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            return RedirectToAction(nameof(Receipts));
        }

        [HttpGet]
        public async Task<IActionResult> ReceiptDetails(int id)
        {
            var receipt = await _db.WasteReceipts
                .Include(r => r.Schedule)!.ThenInclude(s => s!.User)
                .Include(r => r.Details)!.ThenInclude(d => d.WasteType)
                .FirstOrDefaultAsync(r => r.ReceiptId == id);
            if (receipt == null) return NotFound();
            return View(receipt);
        }
    }
}
