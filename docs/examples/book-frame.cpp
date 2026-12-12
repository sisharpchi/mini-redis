#include <array>
#include <cstdint>
#include <iomanip>
#include <iostream>
#include <string_view>
#include <vector>

void append_u32_le(std::vector<std::uint8_t>& bytes, std::uint32_t number)
{
    for (int byte = 0; byte < 4; ++byte) {
        bytes.push_back(static_cast<std::uint8_t>(number & 0xff));
        number >>= 8;
    }
}

int main()
{
    const std::array<std::string_view, 3> arguments{"set", "name", "Ada"};
    std::vector<std::uint8_t> body;
    append_u32_le(body, static_cast<std::uint32_t>(arguments.size()));

    for (const auto argument : arguments) {
        append_u32_le(body, static_cast<std::uint32_t>(argument.size()));
        body.insert(body.end(), argument.begin(), argument.end());
    }

    std::vector<std::uint8_t> frame;
    append_u32_le(frame, static_cast<std::uint32_t>(body.size()));
    frame.insert(frame.end(), body.begin(), body.end());

    std::cout << std::hex << std::setfill('0');
    for (const auto byte : frame)
        std::cout << std::setw(2) << static_cast<unsigned>(byte) << ' ';
    std::cout << '\n';
}
