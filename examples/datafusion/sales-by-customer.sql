SELECT
    c.customer_name,
    COUNT(*) AS orders,
    CAST(SUM(s.amount) AS DECIMAL(12, 2)) AS total_amount
FROM sales AS s
JOIN customers AS c ON s.customer_id = c.customer_id
WHERE c.country = 'BE'
GROUP BY c.customer_name
ORDER BY total_amount DESC;
