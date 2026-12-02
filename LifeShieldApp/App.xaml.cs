using Microsoft.Extensions.DependencyInjection;

namespace LifeShieldApp
{
    public partial class App : Application
    {
        private readonly IServiceProvider _serviceProvider;

        public App(IServiceProvider serviceProvider)
        {
            InitializeComponent();
            _serviceProvider = serviceProvider;
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            var integrity = _serviceProvider.GetRequiredService<IAppIntegritySecurityService>();
            var googleAuth = _serviceProvider.GetRequiredService<IGoogleAuthService>();
            integrity.EnforceFailSafeIfCompromised(() =>
            {
                try
                {
                    googleAuth.SignOutAsync().GetAwaiter().GetResult();
                }
                catch
                {
                    // Ignore sign-out errors during emergency fail-safe wipe.
                }
            });

            bool hasCompletedOnboarding = Preferences.Default.Get(
                PermissionOnboardingViewModel.OnboardingCompletedPreferenceKey,
                false);

            if (!hasCompletedOnboarding)
            {
                var onboardingPage = _serviceProvider.GetRequiredService<PermissionOnboardingPage>();
                return new Window(onboardingPage);
            }

            return new Window(new AppShell());
        }
    }
}