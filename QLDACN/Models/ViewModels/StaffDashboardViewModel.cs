namespace QLDACN.Models.ViewModels
{
    public class StaffDashboardViewModel
    {
        public int TotalReceipts { get; set; }
        public int TotalRedemptions { get; set; }
        public int ApprovedSchedules { get; set; }
        public int PendingSchedules { get; set; }
        public int CompletedRedemptions { get; set; }
        public int PendingRedemptions { get; set; }
        public int TotalUsers { get; set; }
        public List<string> UserGrowthLabels { get; set; } = new List<string>();
        public List<int> UserGrowthData { get; set; } = new List<int>();
        public List<TopGiftViewModel> TopGifts { get; set; } = new List<TopGiftViewModel>();
        public List<TopWasteTypeViewModel> TopWasteTypes { get; set; } = new List<TopWasteTypeViewModel>();
    }

    public class TopGiftViewModel
    {
        public string GiftName { get; set; } = string.Empty;
        public int TotalRedeemed { get; set; }
    }

    public class TopWasteTypeViewModel
    {
        public string WasteTypeName { get; set; } = string.Empty;
        public decimal TotalQuantity { get; set; }
        public string Unit { get; set; } = string.Empty;
    }
}
