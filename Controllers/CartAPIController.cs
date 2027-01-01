using AutoMapper;

using Mango.MessageBus;
using Mango.Services.ShoppingCartAPI.Data;
using Mango.Services.ShoppingCartAPI.Models;
using Mango.Services.ShoppingCartAPI.Models.Dto;
using Mango.Services.ShoppingCartAPI.Service.IService;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using System.Reflection.PortableExecutable;
using System.Security.Claims;

namespace Mango.Services.ShoppingCartAPI.Controllers
{
    [Authorize]
    [Route("api/cart")]
    [ApiController]
    public class CartAPIController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly IMapper _mapper;
        private readonly IMessageProducer _messageBus;

        /// <summary>
        /// Dont Make it private readonly, else it will be null.
        /// </summary>
        private IProductService _productService;
        private ICouponService _couponService;
        private IConfiguration _configuration;
        private readonly ShoppingCartQueueOptions _queueSettings;
        private readonly ResponseDto _response;

        public CartAPIController(AppDbContext db, IMapper mapper
                                , IProductService productService
                                , ICouponService couponService
                                , IMessageProducer messageBus
                                , IConfiguration configuration
                                , IOptions<ShoppingCartQueueOptions> queueOptions)
        {
            _db = db;
            _mapper = mapper;
            _messageBus = messageBus;
            _productService = productService;
            _couponService = couponService;
            _configuration = configuration;
            _queueSettings = queueOptions.Value;
            _response = new ResponseDto();
        }
        private string? GetCurrentUserId()
        {
            return User.FindFirstValue("sub")
                ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        }

        [HttpGet("GetCart/{userId}")]
        public async Task<ActionResult<ResponseDto>> GetCart(string userId)
        {
            var callerId = GetCurrentUserId();

            if (string.IsNullOrWhiteSpace(callerId) || callerId != userId)
            {
                return Forbid();
            }
            try
            {
                CartDto cart = new CartDto()
                {
                    CartHeader = _mapper.Map<CartHeaderDto>(_db.CartHeaders.FirstOrDefault(u => u.UserId == userId))
                };

                if (cart.CartHeader != null)
                {

                    cart.CartDetails = _mapper.Map<IEnumerable<CartDetailsDto>>(_db.CartDetails
                                    .Where(u => u.CartHeaderId == cart.CartHeader.CartHeaderId));

                    /// Why to fetch all products? Improvement scope here. 
                    /// TODO: Improve loading of products in cart.
                    IEnumerable<ProductDto> productDtos = await _productService.GetProducts();

                    foreach (var item in cart.CartDetails)
                    {
                        /// ProductId must be avaialable in database, else it will fail.
                        /// This is tight coupling with database.
                        /// SDE Observation.
                        item.Product = productDtos.FirstOrDefault(u => u.Id == item.ProductId);

                        /// Apply coupon here. Fetch Coupon details, if available and active
                        /// compute final prices accordingly
                        /// update tha cart and return. Checking coupon here enables us to
                        /// apply coupon productwise.

                        cart.CartHeader.CartTotal += (item.Count * item.Product.Price);
                    }

                    if (!string.IsNullOrWhiteSpace(cart.CartHeader.CouponCode))
                    {
                        var coupon = await _couponService.GetCoupon(
                            cart.CartHeader.CouponCode
                        );

                        if (coupon != null)
                        {
                            decimal subtotal =
                                (decimal)cart.CartHeader.CartTotal;

                            decimal discount = 0m;

                            if (coupon.Percent.HasValue)
                            {
                                if (coupon.Percent.Value is 5 or 10 or 20)
                                {
                                    discount = Math.Round(
                                        subtotal * coupon.Percent.Value / 100m,
                                        2,
                                        MidpointRounding.AwayFromZero
                                    );
                                }
                            }
                            else if (
                                cart.CartHeader.CartTotal > coupon.MinAmount
                            )
                            {
                                discount = (decimal)coupon.DiscountAmount;
                            }

                            discount = Math.Clamp(
                                discount,
                                0m,
                                subtotal
                            );

                            cart.CartHeader.Discount = (double)discount;

                            cart.CartHeader.CartTotal =
                                (double)(subtotal - discount);
                        }
                    }
                }

                _response.Result = cart;
            }
            catch (Exception ex)
            {
                _response.IsSuccess = false;
                _response.Result = false;
                _response.Message = ex.Message;
            }
            return _response;
        }

        [HttpPost("ApplyCoupon")]
        public async Task<ActionResult<ResponseDto>> ApplyCoupon(
            [FromBody] CartDto cartDto)
        {
            var callerId = GetCurrentUserId();

            if (string.IsNullOrWhiteSpace(callerId) ||
                callerId != cartDto?.CartHeader?.UserId)
            {
                return Forbid();
            }

            try
            {
                var cartHeaderFromDb =
                    await _db.CartHeaders.FirstOrDefaultAsync(
                        u => u.UserId == callerId
                    );

                if (cartHeaderFromDb == null)
                {
                    return NotFound(new ResponseDto
                    {
                        IsSuccess = false,
                        Message = "Cart not found."
                    });
                }

                var code = cartDto.CartHeader.CouponCode?
                    .Trim()
                    .ToUpperInvariant();

                if (!string.IsNullOrWhiteSpace(code))
                {
                    var coupon = await _couponService.GetCoupon(code);

                    if (coupon == null)
                    {
                        return BadRequest(new ResponseDto
                        {
                            IsSuccess = false,
                            Message =
                                "Coupon is invalid, expired or unavailable."
                        });
                    }
                }

                cartHeaderFromDb.CouponCode = code ?? "";

                await _db.SaveChangesAsync();

                _response.Result = true;
                _response.IsSuccess = true;

                return Ok(_response);
            }
            catch (Exception)
            {
                return StatusCode(503, new ResponseDto
                {
                    IsSuccess = false,
                    Message = "Unable to apply the coupon."
                });
            }
        }

        [HttpPost("RemoveCoupon")]
        public async Task<ActionResult<ResponseDto>> RemoveCoupon(
            [FromBody] CartDto cartDto)
        {
            var callerId = GetCurrentUserId();

            if (string.IsNullOrWhiteSpace(callerId) ||
                callerId != cartDto?.CartHeader?.UserId)
            {
                return Forbid();
            }

            cartDto.CartHeader.CouponCode = "";

            return await ApplyCoupon(cartDto);
        }
        //TODO: Draw relations between all dtos and models related to cart
        [HttpPost("CartUpsert")]
        public async Task<ActionResult<ResponseDto>> CartUpsert(CartDto cartDto)
        {
            var callerId = GetCurrentUserId();

            if (string.IsNullOrWhiteSpace(callerId) ||
                callerId != cartDto.CartHeader?.UserId)
            {
                return Forbid();
            }

            var item = cartDto.CartDetails?.FirstOrDefault();

            if (item == null || item.Count <= 0 || item.ProductId <= 0)
            {
                return BadRequest(new ResponseDto
                {
                    IsSuccess = false,
                    Message = "Invalid product or quantity."
                });
            }
            try
            {
                var cartHeaderFromDb = await _db.CartHeaders.AsNoTracking()
                                                .FirstOrDefaultAsync(u => u.UserId == cartDto.CartHeader.UserId);
                if (cartHeaderFromDb == null)
                {
                    // Create new cart header and details
                    CartHeader cartHeader = _mapper.Map<CartHeader>(cartDto.CartHeader);
                    _db.CartHeaders.Add(cartHeader);
                    await _db.SaveChangesAsync();

                    cartDto.CartDetails.First().CartHeaderId = cartHeader.CartHeaderId;
                    CartDetails cartDetails = _mapper.Map<CartDetails>(cartDto.CartDetails.First());
                    _db.CartDetails.Add(cartDetails);
                    await _db.SaveChangesAsync();
                }
                else
                {
                    // If cart header exists, check for cart details
                    // If details for the product do not exist, create them

                    //TODO: Review this part AsNoTracking() how it can benfit us here

                    var cartDetailsFromDb = await _db.CartDetails.AsNoTracking().FirstOrDefaultAsync(
                        u => u.ProductId == cartDto.CartDetails.First().ProductId
                        && u.CartHeaderId == cartHeaderFromDb.CartHeaderId);

                    if (cartDetailsFromDb == null)
                    {
                        //create cart details
                        cartDto.CartDetails.First().CartHeaderId = cartHeaderFromDb.CartHeaderId;
                        CartDetails cartDetails = _mapper.Map<CartDetails>(cartDto.CartDetails.First());
                        _db.CartDetails.Add(cartDetails);
                        await _db.SaveChangesAsync();
                    }
                    else
                    {
                        //update the count / cart details
                        cartDto.CartDetails.First().Count += cartDetailsFromDb.Count;

                        //TODO: Review if we need to map all properties or just the count
                        cartDto.CartDetails.First().CartHeaderId = cartDetailsFromDb.CartHeaderId;
                        cartDto.CartDetails.First().CartDetailsId = cartDetailsFromDb.CartDetailsId;

                        CartDetails cartDetails = _mapper.Map<CartDetails>(cartDto.CartDetails.First());
                        _db.CartDetails.Update(cartDetails);
                        //_db.SaveChanges();
                        await _db.SaveChangesAsync();
                    }
                }
                _response.Result = cartDto;

                //TODOD: For now, cart values are updating as of UserId provided.
                //Check second last commit for more details before this commit.
                //This works for now with user only client. And no other client present in flow -
                //like inventory management, order management etc.
            }
            catch (Exception ex)
            {
                _response.IsSuccess = false;
                _response.Message = ex.Message;
            }
            return _response;
        }

        [HttpPost("RemoveCart")]
        public async Task<ActionResult<ResponseDto>> RemoveCart(
            [FromBody] int cartDetailsId)
        {
            var callerId = GetCurrentUserId();

            if (string.IsNullOrWhiteSpace(callerId))
            {
                return Unauthorized();
            }

            try
            {
                var cartDetails = await _db.CartDetails
                    .FirstOrDefaultAsync(item =>
                        item.CartDetailsId == cartDetailsId &&
                        item.CartHeader.UserId == callerId);

                if (cartDetails == null)
                {
                    return NotFound(new ResponseDto
                    {
                        IsSuccess = false,
                        Message = "Cart item not found."
                    });
                }

                int totalCountOfCartItem = _db.CartDetails
                                              .Where(u => u.CartHeaderId == cartDetails.CartHeaderId).Count();

                _db.CartDetails.Remove(cartDetails);
                if (totalCountOfCartItem == 1)
                {
                    var cartHeaderToRemove = await _db.CartHeaders
                                             .FirstOrDefaultAsync(u => u.CartHeaderId == cartDetails.CartHeaderId);

                    _db.CartHeaders.Remove(cartHeaderToRemove);
                }

                await _db.SaveChangesAsync();

                _response.Result = true;
            }
            catch (Exception ex)
            {
                _response.IsSuccess = false;
                _response.Message = ex.Message;
            }
            return _response;
        }

        [HttpPost("ClearCart/{userId}")]
        public async Task<ActionResult<ResponseDto>> ClearCart(string userId)
        {
            // JwtBearer maps "sub" to ClaimTypes.NameIdentifier by default, so check both.
            var callerId = User.FindFirstValue("sub")
                           ?? User.FindFirstValue(ClaimTypes.NameIdentifier);

            // Destructive action: only the cart owner may clear their own cart.
            if (string.IsNullOrWhiteSpace(callerId) || callerId != userId)
            {
                return Forbid();
            }

            try
            {
                // ExecuteDeleteAsync runs immediately (outside SaveChanges),
                // so wrap both deletes in a transaction to keep them atomic.
                await using var transaction = await _db.Database.BeginTransactionAsync();

                await _db.CartDetails
                    .Where(u => u.CartHeader.UserId == userId)
                    .ExecuteDeleteAsync();

                await _db.CartHeaders
                    .Where(u => u.UserId == userId)
                    .ExecuteDeleteAsync();

                await transaction.CommitAsync();

                _response.Result = true;
            }
            catch (Exception ex)
            {
                _response.IsSuccess = false;
                _response.Message = ex.Message;
            }

            return _response;
        }

        [HttpPost("EmailCartRequest")]
        public async Task<ResponseDto> EmailCartRequest([FromBody] CartDto cartDto)
        {
            try
            {
                var queueName = _queueSettings.EmailShoppingCartQueue;

                // EmailAPI owns the dead-letter topology and declares this queue with
                // these arguments; the declarations must match or RabbitMQ rejects
                // the second one with PRECONDITION_FAILED (406).
                var queueOptions = new RabbitMqQueueOptions
                {
                    Arguments = new Dictionary<string, object?>
                    {
                        ["x-dead-letter-exchange"] = _queueSettings.EmailDeadLetterExchange,
                        ["x-dead-letter-routing-key"] = queueName
                    }
                };

                await _messageBus.SendMessage(
                    cartDto, queueName, Guid.NewGuid().ToString(), queueOptions);
                _response.Result = true;
            }
            catch (Exception ex)
            {
                _response.IsSuccess = false;
                _response.Message = ex.Message;
            }
            return _response;
        }
    }
}
