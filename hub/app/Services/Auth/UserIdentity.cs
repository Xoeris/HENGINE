using System;

namespace HENGINEHub.Services.Auth
{
    public static class UserIdentity
    {
        public static string DisplayName => AuthSession.IsLoggedIn && !string.IsNullOrWhiteSpace(AuthSession.UserDisplayName)
            ? AuthSession.UserDisplayName
            : "Guest";

        public static string PlanTier
        {
            get
            {
                if (!AuthSession.IsLoggedIn) return "Free";
                if (AuthSession.IsAdmin) return "Admin";
                var t = AuthSession.SubscriptionTier;
                if (string.IsNullOrWhiteSpace(t) || t.Equals("free", StringComparison.OrdinalIgnoreCase)) return "Free";
                if (t.Equals("pro", StringComparison.OrdinalIgnoreCase)) return "Pro";
                if (t.Equals("ultra", StringComparison.OrdinalIgnoreCase)) return "Ultra";
                return char.ToUpperInvariant(t[0]) + t.Substring(1);
            }
        }

        public static string AvatarInitial
        {
            get
            {
                var name = DisplayName;
                if (string.IsNullOrWhiteSpace(name) || name == "Guest") return "?";
                return name.Trim()[0].ToString().ToUpperInvariant();
            }
        }

        public static bool IsLoggedIn => AuthSession.IsLoggedIn;
        public static string UserEmail => AuthSession.UserEmail;

        public static void SetDisplayName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            AuthSession.UpdateProfile(null, name.Trim());
        }

        public static void SetLoggedIn(string email, string username, string token = "", string tier = "free") => 
            AuthSession.SetLoggedIn(email, username, token, tier);

        public static void Logout() => AuthSession.Logout();
    }
}
