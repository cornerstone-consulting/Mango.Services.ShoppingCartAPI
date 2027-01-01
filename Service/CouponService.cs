using Mango.Services.ShoppingCartAPI.Models.Dto;
using Mango.Services.ShoppingCartAPI.Service.IService;
using Newtonsoft.Json;
using System.Net;

namespace Mango.Services.ShoppingCartAPI.Service
{
    public class CouponService : ICouponService
    {
        private readonly IHttpClientFactory _httpClient;

        public CouponService(IHttpClientFactory httpClient)
        {
            _httpClient = httpClient;
        }

        public async Task<CouponDto?> GetCoupon(string couponCode)
        {
            if (string.IsNullOrWhiteSpace(couponCode))
            {
                return null;
            }

            var code = couponCode.Trim().ToUpperInvariant();

            var encodedCode = Uri.EscapeDataString(code);

            var client = _httpClient.CreateClient("Coupon");

            var endpoint = code.StartsWith(
                "MANGO-",
                StringComparison.OrdinalIgnoreCase)
                ? $"/api/coupon/ValidateMyCoupon/{encodedCode}"
                : $"/api/coupon/GetByCode/{encodedCode}";

            using var response = await client.GetAsync(endpoint);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();

            var apiContent =
                await response.Content.ReadAsStringAsync();

            var result =
                JsonConvert.DeserializeObject<ResponseDto>(
                    apiContent
                );

            if (result == null ||
                !result.IsSuccess ||
                result.Result == null)
            {
                return null;
            }

            var coupon =
                JsonConvert.DeserializeObject<CouponDto>(
                    Convert.ToString(result.Result)!
                );

            if (coupon == null ||
                string.IsNullOrWhiteSpace(coupon.CouponCode))
            {
                return null;
            }

            return coupon;
        }
    }
}