using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Riaya.Application.Features.Bookings.DTOs;
using Riaya.Application.Features.Payments.DTOs;
using Riaya.Application.Features.Payments.Interfaces;
using Riaya.Domain.Entities;
using Riaya.Domain.Enums;
using Riaya.Domain.Exceptions;
using Riaya.Persistence.Context;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Riaya.Infrastructure.Services.Payments;

public class PaymentService : IPaymentService
{
    private readonly AppDbContext _context;
    private readonly IConfiguration _config;
    private readonly HttpClient _http;

    private string ApiKey => _config["Paymob:ApiKey"]!;
    private string IntegrationId => _config["Paymob:IntegrationId"]!;
    private string IframeId => _config["Paymob:IframeId"]!;
    private string HmacSecret => _config["Paymob:HmacSecret"]!;

    private const string BaseUrl = "https://accept.paymob.com/api";

    public PaymentService(AppDbContext context, IConfiguration config)
    {
        _context = context;
        _config = config;
        _http = new HttpClient();
    }

    // ═══════════════════════════════════════════════════
    // STEP 1 — Initiate Payment
    // ═══════════════════════════════════════════════════
    public async Task<InitiatePaymentResponse> InitiatePaymentAsync(Guid userId, Guid clinicId, InitiatePaymentRequest request)
    {
        // 1. Get patient
        var patient = await _context.Patients
            .Include(p => p.User)
            .FirstOrDefaultAsync(p => p.UserId == userId && p.ClinicId == clinicId)
            ?? throw new NotFoundException("Patient not found");

        // 2. Get slot
        var slot = await _context.TimeSlots
            .FirstOrDefaultAsync(t => t.Id == request.TimeSlotId && t.ClinicId == clinicId)
            ?? throw new NotFoundException("TimeSlot not found");

        if (slot.StartAtUtc <= DateTime.UtcNow)
            throw new ConflictException("This time slot is in the past");

        var slotTaken = await _context.Bookings
            .AnyAsync(b => b.TimeSlotId == slot.Id && b.Status != BookingStatus.Cancelled);

        if (slotTaken)
            throw new ConflictException("This slot is already booked");

        // 3. Save the payment first, so we own the id we send to Paymob as merchant_order_id
        var payment = new Payment
        {
            PatientId = patient.Id,
            TimeSlotId = slot.Id,
            ClinicId = clinicId,
            Reason = request.Reason,
            Amount = slot.Price,
            Status = PaymentStatus.Pending
        };

        _context.Payments.Add(payment);
        await _context.SaveChangesAsync();

        // 4. Get Paymob auth token
        var authToken = await GetAuthTokenAsync();

        // 5. Create Paymob order (merchant_order_id = our payment id, so the callback can find it)
        var amountCents = (int)(slot.Price * 100);
        var paymobOrderId = await CreatePaymobOrderAsync(authToken, amountCents, payment.Id);

        // 6. Get payment key
        var paymentKey = await GetPaymentKeyAsync(
            authToken,
            amountCents,
            paymobOrderId,
            patient.User.FirstName,
            patient.User.LastName,
            patient.User.Email
        );

        payment.PaymobOrderId = paymobOrderId.ToString();
        payment.PaymobPaymentKey = paymentKey;
        await _context.SaveChangesAsync();

        return new InitiatePaymentResponse
        {
            PaymentKey = paymentKey,
            IframeUrl = $"https://accept.paymob.com/api/acceptance/iframes/{IframeId}?payment_token={paymentKey}",
            PaymentId = payment.Id
        };
    }

    // ═══════════════════════════════════════════════════
    // STEP 2 — Handle Paymob Callback (Webhook)
    // ═══════════════════════════════════════════════════
    public async Task<bool> HandleCallbackAsync(PaymobCallbackDto callback, string? hmac)
    {
        if (callback?.Obj == null)
            return false;

        // 1. Signature first. Nothing in the payload is trusted before this check.
        if (!VerifyHmac(hmac, callback.Obj))
            return false;

        if (callback.Type != "TRANSACTION")
            return false;

        if (!callback.Obj.Success)
            return false;

        if (!Guid.TryParse(callback.Obj.Order?.MerchantOrderId, out var paymentId))
            return false;

        var payment = await _context.Payments
            .FirstOrDefaultAsync(p => p.Id == paymentId);

        if (payment == null || payment.Status == PaymentStatus.Success)
            return false;

        // 2. The amount must be the one we asked for.
        if (callback.Obj.AmountCents != (int)(payment.Amount * 100))
        {
            payment.Status = PaymentStatus.Failed;
            await _context.SaveChangesAsync();
            return false;
        }

        // 3. The slot must still be free (someone else may have booked it meanwhile).
        var slotTaken = await _context.Bookings
            .AnyAsync(b => b.TimeSlotId == payment.TimeSlotId && b.Status != BookingStatus.Cancelled);

        if (slotTaken)
        {
            payment.Status = PaymentStatus.Failed;
            await _context.SaveChangesAsync();
            return false;
        }

        var booking = new Booking
        {
            PatientId = payment.PatientId,
            DoctorId = payment.TimeSlot.DoctorId,
            TimeSlotId = payment.TimeSlotId,
            ClinicId = payment.ClinicId,
            Reason = payment.Reason,
            Status = BookingStatus.Confirmed
        };

        _context.Bookings.Add(booking);

        payment.Status = PaymentStatus.Success;
        payment.BookingId = booking.Id;

        await _context.SaveChangesAsync();
        return true;
    }

    // ═══════════════════════════════════════════════════
    // PAYMOB HELPERS
    // ═══════════════════════════════════════════════════

    private async Task<string> GetAuthTokenAsync()
    {
        var response = await _http.PostAsJsonAsync($"{BaseUrl}/auth/tokens", new { api_key = ApiKey });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        return result.GetProperty("token").GetString()!;
    }

    private async Task<int> CreatePaymobOrderAsync(string authToken, int amountCents, Guid merchantOrderId)
    {
        var body = new
        {
            auth_token = authToken,
            delivery_needed = false,
            amount_cents = amountCents,
            currency = "EGP",
            merchant_order_id = merchantOrderId.ToString(),
            items = Array.Empty<object>()
        };

        var response = await _http.PostAsJsonAsync($"{BaseUrl}/ecommerce/orders", body);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        return result.GetProperty("id").GetInt32();
    }

    private async Task<string> GetPaymentKeyAsync(
        string authToken,
        int amountCents,
        int orderId,
        string firstName,
        string lastName,
        string email)
    {
        var body = new
        {
            auth_token = authToken,
            amount_cents = amountCents,
            expiration = 3600,
            order_id = orderId,
            billing_data = new
            {
                first_name = firstName,
                last_name = lastName,
                email = email,
                phone_number = "NA",
                apartment = "NA",
                floor = "NA",
                street = "NA",
                building = "NA",
                shipping_method = "NA",
                postal_code = "NA",
                city = "NA",
                country = "EG",
                state = "NA"
            },
            currency = "EGP",
            integration_id = int.Parse(IntegrationId)
        };

        var response = await _http.PostAsJsonAsync($"{BaseUrl}/acceptance/payment_keys", body);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        return result.GetProperty("token").GetString()!;
    }

    // ═══════════════════════════════════════════════════
    // HMAC Verification
    // ═══════════════════════════════════════════════════
    /// <summary>
    /// Paymob signs the transaction fields in a fixed order with HMAC-SHA512.
    /// Any mismatch means the request did not come from Paymob.
    /// </summary>
    public bool VerifyHmac(string? receivedHmac, PaymobTransactionObj obj)
    {
        if (string.IsNullOrWhiteSpace(receivedHmac))
            return false;

        if (string.IsNullOrWhiteSpace(HmacSecret))
            return false;

        static string Value(object? value) => value switch
        {
            null => string.Empty,
            bool b => b ? "true" : "false",
            JsonElement e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : e.ToString(),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };

        var message = string.Concat(
            Value(obj.AmountCents),
            Value(obj.CreatedAt),
            Value(obj.Currency),
            Value(obj.ErrorOccured),
            Value(obj.HasParentTransaction),
            Value(obj.Id),
            Value(obj.IntegrationId),
            Value(obj.Is3DSecure),
            Value(obj.IsAuth),
            Value(obj.IsCapture),
            Value(obj.IsRefunded),
            Value(obj.IsStandalonePayment),
            Value(obj.IsVoided),
            Value(obj.Order?.Id),
            Value(obj.Owner),
            Value(obj.Pending),
            Value(obj.SourceData?.Pan),
            Value(obj.SourceData?.SubType),
            Value(obj.SourceData?.Type),
            Value(obj.Success));

        using var hmac = new HMACSHA512(Encoding.UTF8.GetBytes(HmacSecret));
        var computed = hmac.ComputeHash(Encoding.UTF8.GetBytes(message));

        byte[] received;
        try
        {
            received = Convert.FromHexString(receivedHmac.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        return received.Length == computed.Length &&
               CryptographicOperations.FixedTimeEquals(computed, received);
    }
}
