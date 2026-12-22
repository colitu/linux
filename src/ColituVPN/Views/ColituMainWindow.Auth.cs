using System.Net.Mail;
using Avalonia.Automation;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using v2rayN.Desktop.Services;

namespace v2rayN.Desktop.Views;

/// <summary>Sign-in steps, like the phones: pick a method, then the password or the e-mailed code.</summary>
public enum ColituAuthStep
{
    Choose,
    Password,
    Code
}

public partial class ColituMainWindow
{
    private const int MinPasswordLength = 10;
    private bool _registerMode;
    private ColituAuthStep _authStep = ColituAuthStep.Choose;
    private bool _signInCodeSent;
    private bool _browserWaiting;
    private bool _passwordVisible;
    private bool _authBusy;

    private void WireAuth()
    {
        foreach (var box in new[] { EmailBox, PasswordBox, PasswordRepeatBox, SignInCodeBox })
        {
            box.KeyDown += async (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    await SubmitAuthAsync();
                }
            };
        }
        SignInCodeBox.TextChanged += (_, _) => KeepDigits(SignInCodeBox);
        AuthSubmitButton.Click += async (_, _) => await SubmitAuthAsync();
        ShowPasswordButton.Click += (_, _) => TogglePasswordVisibility();
        ForgotButton.Click += (_, _) => ShowReset(EmailBox.Text?.Trim() ?? "");
        TermsLink.Click += (_, _) => OpenUrl(LocalizedPath("/legal/terms"));
        AuthTermsLink.Click += (_, _) => OpenUrl(LocalizedPath("/legal/terms"));
        AuthPrivacyLink.Click += (_, _) => OpenUrl(LocalizedPath("/legal/privacy"));
        AuthSiteLink.Click += (_, _) => OpenUrl(LocalizedPath("/"));
        GoogleSignInButton.Click += async (_, _) => await BrowserSignInAsync(ColituBrowserSignIn.ProviderGoogle);
        TelegramSignInButton.Click += async (_, _) => await BrowserSignInAsync(ColituBrowserSignIn.ProviderTelegram);
        BrowserSignInCancelButton.Click += (_, _) => _browserSignInCts?.Cancel();
        AuthMethodCodeButton.Click += (_, _) => SetAuthStep(ColituAuthStep.Code);
        AuthMethodPasswordButton.Click += (_, _) => SetAuthStep(ColituAuthStep.Password);
        AuthCodeInsteadButton.Click += (_, _) => SetAuthStep(ColituAuthStep.Code);
        AuthMethodBackButton.Click += (_, _) => SetAuthStep(ColituAuthStep.Choose);
        AuthSwitchButton.Click += (_, _) => SetRegisterMode(!_registerMode);
        CodeChangeEmailButton.Click += (_, _) =>
        {
            _signInCodeSent = false;
            SignInCodeBox.Text = "";
            HideAuthError();
            ApplyAuthMode();
            EmailBox.Focus();
        };
        CodeResendButton.Click += async (_, _) => await SendSignInCodeAsync();
        SignOutButton.Click += async (_, _) => await GuardAsync("SignOut", SignOutAsync);
        ApplyAuthMode();
    }

    private void ShowAuth()
    {
        _refresh.Stop();
        ShowView(AuthView);
        PasswordBox.Text = "";
        PasswordRepeatBox.Text = "";
        SignInCodeBox.Text = "";
        HideAuthError();
        ApplyAuthMode();
        FocusAuthField();
    }

    /// <summary>Back to the sign-in (not sign-up) screen, on <paramref name="step"/>.</summary>
    private void ResetAuthToLogin(ColituAuthStep step)
    {
        _registerMode = false;
        _authStep = step;
        _signInCodeSent = false;
    }

    private void SetAuthStep(ColituAuthStep step)
    {
        if (_authBusy)
        {
            return;
        }
        _authStep = step;
        _signInCodeSent = false;
        SignInCodeBox.Text = "";
        HideAuthError();
        ApplyAuthMode();
        AnimateAuthCard();
        FocusAuthField();
    }

    private void SetRegisterMode(bool register)
    {
        if (_authBusy)
        {
            return;
        }
        _registerMode = register;
        _authStep = ColituAuthStep.Choose;
        _signInCodeSent = false;
        HideAuthError();
        ApplyAuthMode();
        AnimateAuthCard();
        FocusAuthField();
    }

    private void AnimateAuthCard()
    {
        if (IsLoaded)
        {
            ColituMotion.FadeIn(AuthCard, 8);
        }
    }

    private void FocusAuthField()
    {
        if (!_registerMode && _authStep == ColituAuthStep.Choose)
        {
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (_authStep == ColituAuthStep.Code && !_registerMode && _signInCodeSent)
            {
                SignInCodeBox.Focus();
            }
            else if (string.IsNullOrWhiteSpace(EmailBox.Text) || (_authStep == ColituAuthStep.Code && !_registerMode))
            {
                EmailBox.Focus();
            }
            else
            {
                PasswordBox.Focus();
            }
        }, DispatcherPriority.Input);
    }

    /// <summary>Shows the parts of the screen that belong to the current step.</summary>
    private void ApplyAuthMode()
    {
        var choose = !_registerMode && _authStep == ColituAuthStep.Choose;
        var password = !_registerMode && _authStep == ColituAuthStep.Password;
        var code = !_registerMode && _authStep == ColituAuthStep.Code;

        AuthTitle.IsVisible = _registerMode;
        AuthMethodBackButton.IsVisible = password || code;
        AuthMethodBackButton.Content = "← " + Loc.I["auth.method.back"];
        BrowserSignInPanel.IsVisible = choose || _registerMode;
        BrowserSignInPanel.Margin = new Thickness(0, _registerMode ? 22 : 34, 0, 0);
        BrowserSignInButtons.IsVisible = !_browserWaiting;
        BrowserSignInWaiting.IsVisible = _browserWaiting;
        AuthMethodButtons.IsVisible = choose && !_browserWaiting;
        AuthOrDivider.IsVisible = _registerMode && !_browserWaiting;

        AuthFormPanel.IsVisible = (_registerMode && !_browserWaiting) || password || code;
        RegisterEmailHint.IsVisible = _registerMode;
        PasswordFields.IsVisible = _registerMode || password;
        ForgotButton.IsVisible = password;
        RegisterFields.IsVisible = _registerMode;
        CodeFields.IsVisible = code;
        CodeHint.IsVisible = code && !_signInCodeSent;
        CodeEntry.IsVisible = code && _signInCodeSent;
        CodeSentText.Text = Loc.I.Format("reset.sent", ("email", EmailBox.Text?.Trim() ?? ""));
        PasswordExtras.IsVisible = password;
        CodeLinks.IsVisible = code && _signInCodeSent;
        EmailBox.IsEnabled = !_authBusy && !(code && _signInCodeSent);

        AuthSubmitText.Text = Loc.I[_registerMode ? "auth.submitRegister"
            : code && !_signInCodeSent ? "auth.code.send"
            : "auth.submitLogin"];
        AuthSwitchPrompt.Text = Loc.I[_registerMode ? "auth.have" : "auth.new"];
        AuthSwitchButton.Content = Loc.I[_registerMode ? "auth.submitLogin" : "auth.newLink"];
    }

    private void TogglePasswordVisibility()
    {
        _passwordVisible = !_passwordVisible;
        PasswordBox.RevealPassword = _passwordVisible;
        ShowPasswordButton.Opacity = _passwordVisible ? 1 : 0.8;
        PasswordBox.Focus();
    }

    private async Task SubmitAuthAsync()
    {
        if (_authBusy || !AuthFormPanel.IsVisible)
        {
            return;
        }
        if (!_registerMode && _authStep == ColituAuthStep.Code)
        {
            await (_signInCodeSent ? SubmitSignInCodeAsync() : SendSignInCodeAsync());
            return;
        }

        var email = EmailBox.Text?.Trim() ?? "";
        var password = PasswordBox.Text ?? "";
        var error = ValidateAuth(email, password);
        if (error != null)
        {
            ShowAuthError(error);
            return;
        }

        SetAuthBusy(true);
        HideAuthError();
        try
        {
            var result = _registerMode
                ? await _auth.RegisterAsync("", email, password)
                : await _auth.LoginAsync(email, password);
            if (!result.Success)
            {
                ShowAuthError(result.Error ?? Loc.I["err.generic"]);
                return;
            }

            await ContinueSignInAsync(result, _registerMode);
        }
        catch (Exception ex)
        {
            ShowAuthError(ex is ColituApiException api ? api.Message : Loc.I["err.network"]);
        }
        finally
        {
            SetAuthBusy(false);
        }
    }

    /// <summary>Password-free sign-in, step 1: e-mail a code (also "send the code again").</summary>
    private async Task SendSignInCodeAsync()
    {
        if (_authBusy)
        {
            return;
        }
        var email = EmailBox.Text?.Trim() ?? "";
        if (!IsEmail(email))
        {
            ShowAuthError(Loc.I["auth.err.email"]);
            return;
        }

        SetAuthBusy(true);
        HideAuthError();
        try
        {
            await _auth.RequestSignInCodeAsync(email);
            _signInCodeSent = true;
            SignInCodeBox.Text = "";
        }
        catch (Exception ex)
        {
            ShowAuthError(ex is ColituApiException api ? api.Message : Loc.I["err.network"]);
        }
        finally
        {
            SetAuthBusy(false);
        }
        if (_signInCodeSent)
        {
            Dispatcher.UIThread.Post(() => SignInCodeBox.Focus(), DispatcherPriority.Input);
        }
    }

    /// <summary>Password-free sign-in, step 2: the code; then the same path as a password sign-in.</summary>
    private async Task SubmitSignInCodeAsync()
    {
        var email = EmailBox.Text?.Trim() ?? "";
        var code = SignInCodeBox.Text?.Trim() ?? "";
        if (code.Length != 6 || !code.All(char.IsAsciiDigit))
        {
            ShowAuthError(Loc.I["auth.code.err"]);
            return;
        }

        SetAuthBusy(true);
        HideAuthError();
        try
        {
            var result = await _auth.SignInWithCodeAsync(email, code);
            if (!result.Success)
            {
                ShowAuthError(result.Error ?? Loc.I["err.generic"]);
                return;
            }
            SignInCodeBox.Text = "";
            _signInCodeSent = false;
            await ContinueSignInAsync(result, false);
        }
        catch (Exception ex)
        {
            ShowAuthError(ex is ColituApiException api ? api.Message : Loc.I["err.network"]);
        }
        finally
        {
            SetAuthBusy(false);
        }
    }

    /// <summary>
    /// What follows an accepted sign-in (password, e-mailed code, 2FA code or registration):
    /// the 2FA step, the e-mail confirmation, or the app.
    /// </summary>
    private async Task ContinueSignInAsync(ColituAuthResult result, bool registered)
    {
        PasswordBox.Text = "";
        PasswordRepeatBox.Text = "";
        if (result.RequiresMfa)
        {
            ShowMfa(result);
            return;
        }
        if (result.RequiresEmailVerification)
        {
            ShowVerify(codeJustSent: true);
            return;
        }
        await EnterAppAsync(offline: false);
        if (registered && _auth.CurrentSubscription is { Active: true } subscription)
        {
            ShowToast(PlanTitle(subscription) + " · " + PlanDetailText(subscription));
        }
    }

    private string? ValidateAuth(string email, string password)
    {
        if (!IsEmail(email))
        {
            return Loc.I["auth.err.email"];
        }
        if (password.Length < MinPasswordLength && _registerMode)
        {
            return Loc.I["auth.err.password"];
        }
        if (password.Length == 0)
        {
            return Loc.I["auth.err.password"];
        }
        if (_registerMode && PasswordRepeatBox.Text != password)
        {
            return Loc.I["auth.err.mismatch"];
        }
        if (_registerMode && TermsCheck.IsChecked != true)
        {
            return Loc.I["auth.err.terms"];
        }
        return null;
    }

    private static bool IsEmail(string value)
    {
        if (value.Length is < 3 or > 254 || !value.Contains('@'))
        {
            return false;
        }
        try
        {
            return new MailAddress(value).Address == value;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private CancellationTokenSource? _browserSignInCts;

    private async Task BrowserSignInAsync(string provider)
    {
        if (_authBusy)
        {
            return;
        }
        SetAuthBusy(true);
        HideAuthError();
        using var cts = new CancellationTokenSource();
        _browserSignInCts = cts;
        _browserWaiting = true;
        ApplyAuthMode();
        try
        {
            var result = await _auth.BrowserSignInAsync(provider, cts.Token);
            if (!result.Success)
            {
                ShowAuthError(result.Error ?? Loc.I["err.generic"]);
                return;
            }
            BringToFront();
            await ContinueSignInAsync(result, false);
        }
        catch (OperationCanceledException)
        {
            // "Vazgeç": back to the methods, nothing to report.
        }
        catch (Exception ex)
        {
            ShowAuthError(ex is ColituApiException api ? api.Message : Loc.I["err.network"]);
        }
        finally
        {
            _browserSignInCts = null;
            _browserWaiting = false;
            SetAuthBusy(false);
        }
    }

    private void SetAuthBusy(bool busy)
    {
        _authBusy = busy;
        AuthSubmitButton.IsEnabled = !busy;
        AuthSpinner.IsVisible = busy;
        PasswordBox.IsEnabled = PasswordRepeatBox.IsEnabled = SignInCodeBox.IsEnabled = !busy;
        GoogleSignInButton.IsEnabled = TelegramSignInButton.IsEnabled = !busy;
        AuthMethodCodeButton.IsEnabled = AuthMethodPasswordButton.IsEnabled = !busy;
        AuthMethodBackButton.IsEnabled = AuthSwitchButton.IsEnabled = AuthCodeInsteadButton.IsEnabled = !busy;
        CodeChangeEmailButton.IsEnabled = CodeResendButton.IsEnabled = ForgotButton.IsEnabled = !busy;
        ApplyAuthMode();
    }

    /// <summary>
    /// The sign-in language picker: round flags, the chosen one ringed in lilac,
    /// the others dimmed (the Settings page keeps its text segment).
    /// </summary>
    private void BuildAuthFlags()
    {
        AuthLanguageList.Children.Clear();
        foreach (var language in Loc.Languages)
        {
            var selected = language == Loc.I.Language;
            var flag = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new Image
                {
                    Source = ColituFlags.Get(language switch { "ru" => "ru", "tr" => "tr", _ => "gb" }),
                    Stretch = Stretch.UniformToFill
                }
            };
            var ring = new Ellipse
            {
                Width = 40,
                Height = 40,
                Stroke = Resource<IBrush>("LilacBrush"),
                StrokeThickness = 2,
                IsVisible = selected
            };
            var option = new Button
            {
                Width = 44,
                Height = 44,
                Padding = new Thickness(0),
                Tag = language,
                Theme = Resource<ControlTheme>("LinkButton"),
                Opacity = selected ? 1 : 0.55,
                Content = new Panel { Width = 40, Height = 40, Children = { ring, flag } }
            };
            AutomationProperties.SetName(option, language switch { "ru" => "Русский", "tr" => "Türkçe", _ => "English" });
            ToolTip.SetTip(option, AutomationProperties.GetName(option));
            option.Click += (_, _) => SelectLanguage(language);
            AuthLanguageList.Children.Add(option);
        }
    }

    private void ShowAuthError(string message)
    {
        AuthErrorText.Text = message;
        AuthErrorBox.IsVisible = true;
        ColituMotion.FadeIn(AuthErrorBox, 6);
    }

    private void HideAuthError() => AuthErrorBox.IsVisible = false;

    private async Task SignOutAsync()
    {
        await _vpn.ForgetAccountAsync();
        StopSupportPolling();
        await _auth.LogoutAsync();
        _servers = [];
        _usage = null;
        _planRequired = false;
        ClearNotices();
        ForgetPassport();
        ResetAuthToLogin(ColituAuthStep.Choose);
        ShowAuth();
        // Rules kept from a crashed run need the password to go; say why there is no internet.
        if (_vpn.KillSwitchEngaged)
        {
            ShowKillSwitchRecovery();
        }
    }
}
